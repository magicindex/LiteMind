package main

import (
	"bytes"
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"net/http"
	"net/http/httptest"
	"net/url"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

const (
	testExecutionID1 = "0123456789abcdef0123456789abcdef"
	testExecutionID2 = "1123456789abcdef0123456789abcdef"
	testExecutionID3 = "2123456789abcdef0123456789abcdef"
	testExecutionID4 = "3123456789abcdef0123456789abcdef"
	testExecutionID5 = "4123456789abcdef0123456789abcdef"
)

type executionTestEnv struct {
	app          *App
	mux          *http.ServeMux
	dataDir      string
	aliceToken   string
	bobToken     string
	aliceClient  *Client
	bobClient    *Client
	aliceProject *Project
	bobProject   *Project
	assignment   *Assignment
}

func newExecutionTestEnv(t *testing.T) *executionTestEnv {
	t.Helper()
	dataDir := t.TempDir()
	store, err := newStore(dataDir)
	if err != nil {
		t.Fatal(err)
	}
	executions, err := newExecutionStore(dataDir)
	if err != nil {
		t.Fatal(err)
	}
	app := &App{
		store:      store,
		executions: executions,
		sessions: map[string]sessionInfo{
			"admin-session": {username: "admin", isAdmin: true, exp: time.Now().Add(time.Hour)},
			"alice-session": {username: "alice", exp: time.Now().Add(time.Hour)},
			"bob-session":   {username: "bob", exp: time.Now().Add(time.Hour)},
		},
		bindPath:  filepath.Join(dataDir, "fnos-bindings.json"),
		bindings:  make(map[string]fnosBinding),
		usersPath: filepath.Join(dataDir, "users.json"),
		users: map[string]*User{
			"admin": {Username: "admin", IsAdmin: true},
			"alice": {Username: "alice"},
			"bob":   {Username: "bob"},
		},
	}
	alice, err := store.register(registerRequest{Name: "Alice PC", Hostname: "alice-host", Owner: "alice"}, "127.0.0.1")
	if err != nil {
		t.Fatal(err)
	}
	bob, err := store.register(registerRequest{Name: "Bob PC", Hostname: "bob-host", Owner: "bob"}, "127.0.0.1")
	if err != nil {
		t.Fatal(err)
	}
	aliceProject := store.createProjectWithSteps("Alice Server Project", "alice", nil)
	bobProject := store.createProjectWithSteps("Bob Server Project", "bob", nil)
	now := time.Now()
	assignment := &Assignment{
		ID:          "assignment-alice",
		ProjectID:   aliceProject.ID,
		ProjectName: aliceProject.Name,
		ClientID:    alice.ID,
		Loops:       2,
		Status:      "accepted",
		CreatedAt:   now,
		UpdatedAt:   now,
	}
	store.mu.Lock()
	store.state.Assignments = append(store.state.Assignments, assignment)
	if err := store.saveLocked(); err != nil {
		store.mu.Unlock()
		t.Fatal(err)
	}
	store.mu.Unlock()

	mux := http.NewServeMux()
	mux.HandleFunc("PUT /api/client/executions/{id}", app.authClient(app.handleClientStartExecution))
	mux.HandleFunc("POST /api/client/executions/{id}/logs", app.authClient(app.handleClientExecutionLogs))
	mux.HandleFunc("POST /api/client/executions/{id}/finish", app.authClient(app.handleClientFinishExecution))
	mux.HandleFunc("POST /api/client/assignments/{id}/ack", app.authClient(app.handleClientAckAssignment))
	mux.HandleFunc("GET /api/executions", app.authAPI(app.handleListExecutions))
	mux.HandleFunc("GET /api/executions/{id}", app.authAPI(app.handleGetExecution))
	return &executionTestEnv{
		app:          app,
		mux:          mux,
		dataDir:      dataDir,
		aliceToken:   alice.Token,
		bobToken:     bob.Token,
		aliceClient:  alice,
		bobClient:    bob,
		aliceProject: aliceProject,
		bobProject:   bobProject,
		assignment:   assignment,
	}
}

func (e *executionTestEnv) request(t *testing.T, method, path, clientToken, session string, body any) *httptest.ResponseRecorder {
	t.Helper()
	var payload []byte
	var err error
	if body != nil {
		payload, err = json.Marshal(body)
		if err != nil {
			t.Fatal(err)
		}
	}
	return e.rawRequest(method, path, clientToken, session, payload)
}

func (e *executionTestEnv) rawRequest(method, path, clientToken, session string, payload []byte) *httptest.ResponseRecorder {
	req := httptest.NewRequest(method, path, bytes.NewReader(payload))
	if clientToken != "" {
		req.Header.Set("X-Client-Token", clientToken)
	}
	if session != "" {
		req.Header.Set("X-Session-Token", session)
	}
	w := httptest.NewRecorder()
	e.mux.ServeHTTP(w, req)
	return w
}

func decodeExecutionResponse(t *testing.T, w *httptest.ResponseRecorder, dst any) {
	t.Helper()
	if err := json.Unmarshal(w.Body.Bytes(), dst); err != nil {
		t.Fatalf("响应 %d 不是有效 JSON: %v; body=%s", w.Code, err, w.Body.String())
	}
}

func requireExecutionStatus(t *testing.T, w *httptest.ResponseRecorder, want int) {
	t.Helper()
	if w.Code != want {
		t.Fatalf("HTTP 状态 = %d，期望 %d；body=%s", w.Code, want, w.Body.String())
	}
}

func (e *executionTestEnv) startAlice(t *testing.T, id, source string, loops int) *httptest.ResponseRecorder {
	t.Helper()
	return e.request(t, http.MethodPut, "/api/client/executions/"+id, e.aliceToken, "", map[string]any{
		"projectId":    e.aliceProject.ID,
		"assignmentId": e.assignment.ID,
		"source":       source,
		"loops":        loops,
	})
}

func TestExecutionAuthOwnershipAndServerSnapshots(t *testing.T) {
	env := newExecutionTestEnv(t)

	w := env.startAlice(t, "bad", "remote", 2)
	requireExecutionStatus(t, w, http.StatusBadRequest)
	w = env.request(t, http.MethodPut, "/api/client/executions/"+testExecutionID1, "", "", map[string]any{
		"projectId": env.aliceProject.ID,
	})
	requireExecutionStatus(t, w, http.StatusUnauthorized)
	w = env.request(t, http.MethodPut, "/api/client/executions/"+testExecutionID1, env.bobToken, "", map[string]any{
		"projectId": env.aliceProject.ID,
		"source":    "remote",
		"loops":     1,
	})
	requireExecutionStatus(t, w, http.StatusNotFound)
	w = env.request(t, http.MethodPut, "/api/client/executions/"+testExecutionID1, env.aliceToken, "", map[string]any{
		"projectId":    env.aliceProject.ID,
		"assignmentId": "assignment-not-owned",
	})
	requireExecutionStatus(t, w, http.StatusNotFound)

	w = env.startAlice(t, testExecutionID1, "remote", 2)
	requireExecutionStatus(t, w, http.StatusOK)
	var started Execution
	decodeExecutionResponse(t, w, &started)
	if started.Owner != "alice" || started.ClientID != env.aliceClient.ID || started.ClientName != "Alice PC" {
		t.Fatalf("客户端快照不正确: %+v", started)
	}
	if started.ProjectName != "Alice Server Project" || started.AssignmentID != env.assignment.ID || started.Status != "running" {
		t.Fatalf("项目或任务快照不正确: %+v", started)
	}

	w = env.request(t, http.MethodPost, "/api/client/executions/"+testExecutionID1+"/logs", env.bobToken, "", map[string]any{
		"logs": []map[string]any{{"seq": 1, "time": time.Now(), "message": "not owner"}},
	})
	requireExecutionStatus(t, w, http.StatusNotFound)
	w = env.request(t, http.MethodPost, "/api/client/executions/"+testExecutionID1+"/finish", env.bobToken, "", map[string]any{"status": "failed"})
	requireExecutionStatus(t, w, http.StatusNotFound)

	w = env.request(t, http.MethodGet, "/api/executions", "", "", nil)
	requireExecutionStatus(t, w, http.StatusUnauthorized)
	w = env.request(t, http.MethodGet, "/api/executions/"+testExecutionID1, "", "bob-session", nil)
	requireExecutionStatus(t, w, http.StatusNotFound)
	w = env.request(t, http.MethodGet, "/api/executions", "", "alice-session", nil)
	requireExecutionStatus(t, w, http.StatusOK)
	var aliceList struct {
		Executions []ExecutionSummary `json:"executions"`
		Total      int                `json:"total"`
	}
	decodeExecutionResponse(t, w, &aliceList)
	if aliceList.Total != 1 || len(aliceList.Executions) != 1 {
		t.Fatalf("普通用户只能看到自己的执行记录: %+v", aliceList)
	}
	w = env.request(t, http.MethodGet, "/api/executions/"+testExecutionID1, "", "admin-session", nil)
	requireExecutionStatus(t, w, http.StatusOK)

	env.app.bindFnos("gateway-admin", "Gateway Admin")
	req := httptest.NewRequest(http.MethodGet, "/api/executions/"+testExecutionID1, nil)
	req.Header.Set("X-Trim-Userid", "gateway-admin")
	req.Header.Set("X-Trim-Username", "Gateway Admin")
	req.Header.Set("X-Trim-Isadmin", "true")
	req = req.WithContext(context.WithValue(req.Context(), gatewayContextKey{}, true))
	w = httptest.NewRecorder()
	env.mux.ServeHTTP(w, req)
	requireExecutionStatus(t, w, http.StatusOK)
}

func TestExecutionIdempotencyOrderingAndRestart(t *testing.T) {
	env := newExecutionTestEnv(t)
	w := env.startAlice(t, testExecutionID1, "remote", 2)
	requireExecutionStatus(t, w, http.StatusOK)
	var first Execution
	decodeExecutionResponse(t, w, &first)

	w = env.startAlice(t, testExecutionID1, "remote", 2)
	requireExecutionStatus(t, w, http.StatusOK)
	var retry Execution
	decodeExecutionResponse(t, w, &retry)
	if !retry.StartedAt.Equal(first.StartedAt) || !retry.UpdatedAt.Equal(first.UpdatedAt) {
		t.Fatalf("幂等开始重置了时间: first=%+v retry=%+v", first, retry)
	}
	w = env.startAlice(t, testExecutionID1, "remote", 3)
	requireExecutionStatus(t, w, http.StatusConflict)

	base := time.Date(2026, 12, 10, 10, 0, 0, 0, time.UTC)
	w = env.request(t, http.MethodPost, "/api/client/executions/"+testExecutionID1+"/logs", env.aliceToken, "", map[string]any{
		"logs": []ExecutionLog{{Seq: 2, Time: base, Message: "out of order"}},
	})
	requireExecutionStatus(t, w, http.StatusConflict)
	var seqError struct {
		ExpectedSeq int64 `json:"expectedSeq"`
	}
	decodeExecutionResponse(t, w, &seqError)
	if seqError.ExpectedSeq != 1 {
		t.Fatalf("expectedSeq = %d，期望 1", seqError.ExpectedSeq)
	}
	w = env.request(t, http.MethodPost, "/api/client/executions/"+testExecutionID1+"/logs", env.aliceToken, "", map[string]any{
		"logs": []ExecutionLog{{Seq: 1, Time: base}, {Seq: 3, Time: base}},
	})
	requireExecutionStatus(t, w, http.StatusBadRequest)

	batch := []ExecutionLog{{Seq: 1, Time: base, Message: "one"}, {Seq: 2, Time: base.Add(time.Second), Message: "two"}}
	w = env.request(t, http.MethodPost, "/api/client/executions/"+testExecutionID1+"/logs", env.aliceToken, "", map[string]any{"logs": batch})
	requireExecutionStatus(t, w, http.StatusOK)
	w = env.request(t, http.MethodPost, "/api/client/executions/"+testExecutionID1+"/logs", env.aliceToken, "", map[string]any{"logs": batch})
	requireExecutionStatus(t, w, http.StatusOK)
	var logResult struct {
		LogCount int `json:"logCount"`
	}
	decodeExecutionResponse(t, w, &logResult)
	if logResult.LogCount != 2 {
		t.Fatalf("整批重试产生重复日志，logCount=%d", logResult.LogCount)
	}
	changed := append([]ExecutionLog(nil), batch...)
	changed[0].Message = "changed"
	w = env.request(t, http.MethodPost, "/api/client/executions/"+testExecutionID1+"/logs", env.aliceToken, "", map[string]any{"logs": changed})
	requireExecutionStatus(t, w, http.StatusConflict)
	w = env.request(t, http.MethodPost, "/api/client/executions/"+testExecutionID1+"/logs", env.aliceToken, "", map[string]any{
		"logs": []ExecutionLog{batch[1], {Seq: 3, Time: base.Add(2 * time.Second), Message: "three"}},
	})
	requireExecutionStatus(t, w, http.StatusConflict)
	w = env.request(t, http.MethodPost, "/api/client/executions/"+testExecutionID1+"/logs", env.aliceToken, "", map[string]any{
		"logs": []ExecutionLog{{Seq: 3, Time: base.Add(2 * time.Second), Message: "three"}},
	})
	requireExecutionStatus(t, w, http.StatusOK)

	tooMany := make([]ExecutionLog, 51)
	for i := range tooMany {
		tooMany[i] = ExecutionLog{Seq: int64(i + 4), Time: base}
	}
	w = env.request(t, http.MethodPost, "/api/client/executions/"+testExecutionID1+"/logs", env.aliceToken, "", map[string]any{"logs": tooMany})
	requireExecutionStatus(t, w, http.StatusBadRequest)
	w = env.request(t, http.MethodPost, "/api/client/executions/"+testExecutionID1+"/logs", env.aliceToken, "", map[string]any{
		"logs": []ExecutionLog{{Seq: 4, Time: base, Message: strings.Repeat("x", 4097)}},
	})
	requireExecutionStatus(t, w, http.StatusBadRequest)
	oversized := []byte(`{"logs":[{"seq":4,"time":"2026-12-10T10:00:00Z","message":"` + strings.Repeat("x", maxExecutionBodyBytes) + `"}]}`)
	w = env.rawRequest(http.MethodPost, "/api/client/executions/"+testExecutionID1+"/logs", env.aliceToken, "", oversized)
	requireExecutionStatus(t, w, http.StatusRequestEntityTooLarge)

	w = env.request(t, http.MethodPost, "/api/client/executions/"+testExecutionID1+"/finish", env.aliceToken, "", map[string]any{"status": "running"})
	requireExecutionStatus(t, w, http.StatusBadRequest)
	w = env.request(t, http.MethodPost, "/api/client/executions/"+testExecutionID1+"/finish", env.aliceToken, "", map[string]any{"status": "failed", "error": "boom"})
	requireExecutionStatus(t, w, http.StatusOK)
	var finished Execution
	decodeExecutionResponse(t, w, &finished)
	if finished.Status != "failed" || finished.Error != "boom" || finished.FinishedAt == nil {
		t.Fatalf("结束状态不正确: %+v", finished)
	}
	w = env.request(t, http.MethodPost, "/api/client/executions/"+testExecutionID1+"/finish", env.aliceToken, "", map[string]any{"status": "failed", "error": "boom"})
	requireExecutionStatus(t, w, http.StatusOK)
	var finishRetry Execution
	decodeExecutionResponse(t, w, &finishRetry)
	if finishRetry.FinishedAt == nil || !finishRetry.FinishedAt.Equal(*finished.FinishedAt) {
		t.Fatalf("幂等结束改变了 FinishedAt")
	}
	w = env.request(t, http.MethodPost, "/api/client/executions/"+testExecutionID1+"/finish", env.aliceToken, "", map[string]any{"status": "completed"})
	requireExecutionStatus(t, w, http.StatusConflict)

	if _, err := os.Stat(filepath.Join(env.dataDir, "executions", testExecutionID1+".json")); err != nil {
		t.Fatalf("独立执行文件不存在: %v", err)
	}
	restarted, err := newExecutionStore(env.dataDir)
	if err != nil {
		t.Fatal(err)
	}
	loaded, ok := restarted.forClient(testExecutionID1, env.aliceClient.ID)
	if !ok || loaded.Status != "failed" || len(loaded.Logs) != 3 || loaded.Logs[2].Message != "three" {
		t.Fatalf("重启后执行记录或日志不完整: %+v", loaded)
	}
}

func TestExecutionListFiltersPaginationAndLogPages(t *testing.T) {
	env := newExecutionTestEnv(t)
	for _, tc := range []struct {
		id     string
		source string
		status string
	}{
		{testExecutionID1, "local", "running"},
		{testExecutionID2, "remote", "completed"},
		{testExecutionID3, "local", "canceled"},
	} {
		w := env.startAlice(t, tc.id, tc.source, 1)
		requireExecutionStatus(t, w, http.StatusOK)
		if tc.status != "running" {
			w = env.request(t, http.MethodPost, "/api/client/executions/"+tc.id+"/finish", env.aliceToken, "", map[string]any{"status": tc.status})
			requireExecutionStatus(t, w, http.StatusOK)
		}
	}
	w := env.request(t, http.MethodPut, "/api/client/executions/"+testExecutionID4, env.bobToken, "", map[string]any{
		"projectId": env.bobProject.ID,
		"source":    "local",
		"loops":     1,
	})
	requireExecutionStatus(t, w, http.StatusOK)

	type listResponse struct {
		Executions []ExecutionSummary `json:"executions"`
		Total      int                `json:"total"`
		Page       int                `json:"page"`
		PageSize   int                `json:"pageSize"`
		Retention  int                `json:"retentionDays"`
	}
	getList := func(session, query string) (listResponse, *httptest.ResponseRecorder) {
		w := env.request(t, http.MethodGet, "/api/executions"+query, "", session, nil)
		requireExecutionStatus(t, w, http.StatusOK)
		var response listResponse
		decodeExecutionResponse(t, w, &response)
		return response, w
	}
	page1, rawPage := getList("admin-session", "?page=1&pageSize=2")
	if page1.Total != 4 || len(page1.Executions) != 2 || page1.Page != 1 || page1.PageSize != 2 || page1.Retention != 30 {
		t.Fatalf("第一页分页不正确: %+v", page1)
	}
	var raw struct {
		Executions []map[string]json.RawMessage `json:"executions"`
	}
	decodeExecutionResponse(t, rawPage, &raw)
	if _, exists := raw.Executions[0]["logs"]; exists {
		t.Fatal("列表响应不应包含 Logs")
	}
	page2, _ := getList("admin-session", "?page=2&pageSize=2")
	if page2.Total != 4 || len(page2.Executions) != 2 {
		t.Fatalf("第二页分页不正确: %+v", page2)
	}
	clamped, _ := getList("admin-session", "?pageSize=500")
	if clamped.PageSize != 100 {
		t.Fatalf("pageSize 最大值 = %d，期望 100", clamped.PageSize)
	}
	completed, _ := getList("admin-session", "?status=completed")
	if completed.Total != 1 || completed.Executions[0].ID != testExecutionID2 {
		t.Fatalf("status 筛选不正确: %+v", completed)
	}
	local, _ := getList("admin-session", "?source=local")
	if local.Total != 3 {
		t.Fatalf("source 筛选 total=%d，期望 3", local.Total)
	}
	byClient, _ := getList("admin-session", "?clientId="+url.QueryEscape(env.aliceClient.ID))
	if byClient.Total != 3 {
		t.Fatalf("clientId 筛选 total=%d，期望 3", byClient.Total)
	}
	byProject, _ := getList("admin-session", "?projectId="+url.QueryEscape(env.bobProject.ID))
	if byProject.Total != 1 || byProject.Executions[0].ID != testExecutionID4 {
		t.Fatalf("projectId 筛选不正确: %+v", byProject)
	}
	combined, _ := getList("admin-session", "?source=remote&status=completed")
	if combined.Total != 1 {
		t.Fatalf("组合筛选 total=%d，期望 1", combined.Total)
	}
	aliceOnly, _ := getList("alice-session", "")
	if aliceOnly.Total != 3 {
		t.Fatalf("普通用户可见 total=%d，期望 3", aliceOnly.Total)
	}
	future := time.Now().Add(time.Hour).Format(time.RFC3339)
	fromFuture, _ := getList("admin-session", "?from="+url.QueryEscape(future))
	if fromFuture.Total != 0 {
		t.Fatalf("from 筛选应无结果: %+v", fromFuture)
	}
	past := time.Now().Add(-time.Hour).Format(time.RFC3339)
	toPast, _ := getList("admin-session", "?to="+url.QueryEscape(past))
	if toPast.Total != 0 {
		t.Fatalf("to 筛选应无结果: %+v", toPast)
	}
	w = env.request(t, http.MethodGet, "/api/executions?from=not-a-time", "", "admin-session", nil)
	requireExecutionStatus(t, w, http.StatusBadRequest)

	w = env.startAlice(t, testExecutionID5, "local", 1)
	requireExecutionStatus(t, w, http.StatusOK)
	for start := 1; start <= 501; {
		end := start + 50
		if end > 502 {
			end = 502
		}
		logs := make([]ExecutionLog, 0, end-start)
		for seq := start; seq < end; seq++ {
			logs = append(logs, ExecutionLog{Seq: int64(seq), Time: time.Unix(int64(seq), 0).UTC(), Message: fmt.Sprintf("log-%d", seq)})
		}
		count, err := env.app.executions.appendLogs(testExecutionID5, env.aliceClient.ID, logs)
		if err != nil || count != end-1 {
			t.Fatalf("写入第 %d 条前日志失败: count=%d err=%v", end-1, count, err)
		}
		start = end
	}
	w = env.request(t, http.MethodGet, "/api/executions/"+testExecutionID5, "", "admin-session", nil)
	requireExecutionStatus(t, w, http.StatusOK)
	var detail struct {
		Execution    Execution `json:"execution"`
		HasMore      bool      `json:"hasMore"`
		NextAfterSeq int64     `json:"nextAfterSeq"`
	}
	decodeExecutionResponse(t, w, &detail)
	if len(detail.Execution.Logs) != 500 || !detail.HasMore || detail.NextAfterSeq != 500 {
		t.Fatalf("第一页日志不正确: logs=%d hasMore=%v next=%d", len(detail.Execution.Logs), detail.HasMore, detail.NextAfterSeq)
	}
	w = env.request(t, http.MethodGet, "/api/executions/"+testExecutionID5+"?afterSeq=500", "", "admin-session", nil)
	requireExecutionStatus(t, w, http.StatusOK)
	decodeExecutionResponse(t, w, &detail)
	if len(detail.Execution.Logs) != 1 || detail.Execution.Logs[0].Seq != 501 || detail.HasMore || detail.NextAfterSeq != 501 {
		t.Fatalf("第二页日志不正确: %+v", detail)
	}
}

func TestExecutionRetentionCleanupOnStartupAndSchedule(t *testing.T) {
	t.Setenv("LITEMIND_EXECUTION_RETENTION_DAYS", "")
	dataDir := t.TempDir()
	dir := filepath.Join(dataDir, "executions")
	if err := os.MkdirAll(dir, 0o755); err != nil {
		t.Fatal(err)
	}
	now := time.Now()
	old := &Execution{ID: testExecutionID1, Owner: "alice", Status: "completed", StartedAt: now.Add(-31 * 24 * time.Hour), UpdatedAt: now.Add(-31 * 24 * time.Hour), Logs: []ExecutionLog{}}
	recent := &Execution{ID: testExecutionID2, Owner: "alice", Status: "running", StartedAt: now, UpdatedAt: now, Logs: []ExecutionLog{}}
	if err := writeExecutionAtomic(filepath.Join(dir, old.ID+".json"), old); err != nil {
		t.Fatal(err)
	}
	if err := writeExecutionAtomic(filepath.Join(dir, recent.ID+".json"), recent); err != nil {
		t.Fatal(err)
	}
	store, err := newExecutionStore(dataDir)
	if err != nil {
		t.Fatal(err)
	}
	if store.retentionDays != 30 {
		t.Fatalf("默认保留期 = %d，期望 30", store.retentionDays)
	}
	if _, ok := store.byID[old.ID]; ok {
		t.Fatal("启动清理未移除 30 天前的内存索引")
	}
	if _, err := os.Stat(filepath.Join(dir, old.ID+".json")); !os.IsNotExist(err) {
		t.Fatalf("启动清理未删除过期文件: %v", err)
	}
	if _, ok := store.byID[recent.ID]; !ok {
		t.Fatal("启动清理误删了未过期记录")
	}

	store.mu.Lock()
	store.byID[recent.ID].UpdatedAt = now.Add(-31 * 24 * time.Hour)
	if err := store.saveLocked(store.byID[recent.ID]); err != nil {
		store.mu.Unlock()
		t.Fatal(err)
	}
	store.mu.Unlock()
	if err := store.cleanupExpired(now); err != nil {
		t.Fatal(err)
	}
	if _, ok := store.byID[recent.ID]; ok {
		t.Fatal("定时清理未移除过期记录")
	}

	t.Setenv("LITEMIND_EXECUTION_RETENTION_DAYS", "7")
	configured, err := newExecutionStore(t.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	if configured.retentionDays != 7 {
		t.Fatalf("环境变量保留期 = %d，期望 7", configured.retentionDays)
	}
}

func TestExecutionLogLimitAndAssignmentFinalStatuses(t *testing.T) {
	env := newExecutionTestEnv(t)
	w := env.startAlice(t, testExecutionID1, "local", 1)
	requireExecutionStatus(t, w, http.StatusOK)

	store := env.app.executions
	store.mu.Lock()
	e := cloneExecution(store.byID[testExecutionID1])
	e.Logs = make([]ExecutionLog, maxExecutionLogs-10)
	for i := range e.Logs {
		e.Logs[i] = ExecutionLog{Seq: int64(i + 1), Time: time.Unix(int64(i+1), 0).UTC()}
	}
	if err := store.saveLocked(e); err != nil {
		store.mu.Unlock()
		t.Fatal(err)
	}
	store.byID[e.ID] = e
	store.mu.Unlock()
	lastBatch := make([]ExecutionLog, 10)
	for i := range lastBatch {
		lastBatch[i] = ExecutionLog{Seq: int64(maxExecutionLogs - 9 + i), Time: time.Unix(int64(maxExecutionLogs-9+i), 0).UTC()}
	}
	count, err := store.appendLogs(e.ID, env.aliceClient.ID, lastBatch)
	if err != nil || count != maxExecutionLogs {
		t.Fatalf("写入第 10000 条日志失败: count=%d err=%v", count, err)
	}
	if _, err := store.appendLogs(e.ID, env.aliceClient.ID, []ExecutionLog{{Seq: maxExecutionLogs + 1, Time: time.Now()}}); !errors.Is(err, errExecutionLogLimit) {
		t.Fatalf("超过 10000 条日志未被限制: %v", err)
	}
	count, err = store.appendLogs(e.ID, env.aliceClient.ID, lastBatch)
	if err != nil || count != maxExecutionLogs {
		t.Fatalf("达到上限后的整批重试不幂等: count=%d err=%v", count, err)
	}

	for _, status := range []string{"done", "failed", "canceled"} {
		assignment := &Assignment{ID: "assignment-" + status, ProjectID: env.aliceProject.ID, ClientID: env.aliceClient.ID, Status: "accepted"}
		env.app.store.mu.Lock()
		env.app.store.state.Assignments = append(env.app.store.state.Assignments, assignment)
		env.app.store.mu.Unlock()
		w := env.request(t, http.MethodPost, "/api/client/assignments/"+assignment.ID+"/ack", env.aliceToken, "", map[string]any{"status": status})
		requireExecutionStatus(t, w, http.StatusOK)
	}
}
