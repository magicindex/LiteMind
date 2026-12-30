package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"log"
	"net/http"
	"os"
	"path/filepath"
	"regexp"
	"sort"
	"strconv"
	"strings"
	"sync"
	"time"
)

const (
	defaultExecutionRetentionDays = 30
	maxExecutionBodyBytes         = 256 << 10
	maxExecutionLogMessageBytes   = 4 << 10
	maxExecutionLogsPerBatch      = 50
	maxExecutionLogs              = 10000
	executionLogPageSize          = 500
	staleExecutionThreshold       = 5 * time.Minute
	staleSweepInterval            = 60 * time.Second
	staleStartupGrace             = 2 * time.Minute
)

var (
	errExecutionNotFound = errors.New("执行记录不存在")
	errExecutionConflict = errors.New("执行记录状态冲突")
	errExecutionLogLimit = errors.New("单个执行最多保存 10000 条日志")
)

// ExecutionLog 是客户端按连续序号上报的一条执行日志。
type ExecutionLog struct {
	Seq     int64     `json:"seq"`
	Time    time.Time `json:"time"`
	Message string    `json:"message"`
}

// Execution 独立持久化在 executions/{id}.json，Logs 仅用于详情响应和磁盘存储。
type Execution struct {
	ID           string     `json:"id"`
	Owner        string     `json:"owner"`
	ClientID     string     `json:"clientId"`
	ClientName   string     `json:"clientName"`
	ProjectID    string     `json:"projectId"`
	ProjectName  string     `json:"projectName"`
	AssignmentID string     `json:"assignmentId"`
	Source       string     `json:"source"`
	Loops        int        `json:"loops"`
	Status       string     `json:"status"`
	Error        string     `json:"error"`
	StartedAt    time.Time  `json:"startedAt"`
	FinishedAt   *time.Time `json:"finishedAt"`
	UpdatedAt    time.Time  `json:"updatedAt"`
	// 当前执行卡片由客户端日志中的 [卡片 当前/总数] 前缀解析，旧客户端没有该前缀时保持零值。
	CurrentCard      int            `json:"currentCard,omitempty"`
	CurrentCardTotal int            `json:"currentCardTotal,omitempty"`
	CurrentCommand   string         `json:"currentCommand,omitempty"`
	Logs             []ExecutionLog `json:"logs"`
}

// ExecutionSummary 用于列表响应，避免加载结果中返回完整日志。
type ExecutionSummary struct {
	ID               string     `json:"id"`
	Owner            string     `json:"owner"`
	ClientID         string     `json:"clientId"`
	ClientName       string     `json:"clientName"`
	ProjectID        string     `json:"projectId"`
	ProjectName      string     `json:"projectName"`
	AssignmentID     string     `json:"assignmentId"`
	Source           string     `json:"source"`
	Loops            int        `json:"loops"`
	Status           string     `json:"status"`
	Error            string     `json:"error"`
	StartedAt        time.Time  `json:"startedAt"`
	FinishedAt       *time.Time `json:"finishedAt"`
	UpdatedAt        time.Time  `json:"updatedAt"`
	LogCount         int        `json:"logCount"`
	CurrentCard      int        `json:"currentCard,omitempty"`
	CurrentCardTotal int        `json:"currentCardTotal,omitempty"`
	CurrentCommand   string     `json:"currentCommand,omitempty"`
}

type executionStore struct {
	mu            sync.RWMutex
	dir           string
	retentionDays int
	byID          map[string]*Execution
}

type executionStartRequest struct {
	ProjectID    string `json:"projectId"`
	AssignmentID string `json:"assignmentId"`
	Source       string `json:"source"`
	Loops        int    `json:"loops"`
}

type executionMetadata struct {
	Owner       string
	ClientID    string
	ClientName  string
	ProjectName string
}

type executionListFilter struct {
	Status    string
	Source    string
	ClientID  string
	ProjectID string
	From      *time.Time
	To        *time.Time
	Owner     string
	Admin     bool
}

type executionSequenceError struct {
	Expected int64
}

func (e *executionSequenceError) Error() string {
	return fmt.Sprintf("日志序号不连续，下一条应为 %d", e.Expected)
}

func executionRetentionDays() int {
	if raw := strings.TrimSpace(os.Getenv("LITEMIND_EXECUTION_RETENTION_DAYS")); raw != "" {
		if days, err := strconv.Atoi(raw); err == nil && days > 0 {
			return days
		}
	}
	return defaultExecutionRetentionDays
}

func validExecutionID(id string) bool {
	if len(id) < 16 || len(id) > 64 {
		return false
	}
	for i := 0; i < len(id); i++ {
		c := id[i]
		if (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_' || c == '-' {
			continue
		}
		return false
	}
	return true
}

// newExecutionStore 加载全部独立执行文件，建立内存索引，并立即执行一次保留期清理。
func newExecutionStore(dataDir string) (*executionStore, error) {
	s := &executionStore{
		dir:           filepath.Join(dataDir, "executions"),
		retentionDays: executionRetentionDays(),
		byID:          make(map[string]*Execution),
	}
	if err := os.MkdirAll(s.dir, 0o755); err != nil {
		return nil, err
	}
	entries, err := os.ReadDir(s.dir)
	if err != nil {
		return nil, err
	}
	for _, entry := range entries {
		if entry.IsDir() || !strings.HasSuffix(entry.Name(), ".json") {
			continue
		}
		id := strings.TrimSuffix(entry.Name(), ".json")
		if !validExecutionID(id) {
			continue
		}
		path := filepath.Join(s.dir, entry.Name())
		b, err := os.ReadFile(path)
		if err != nil {
			return nil, fmt.Errorf("读取执行记录 %s 失败: %w", id, err)
		}
		var e Execution
		if err := json.Unmarshal(b, &e); err != nil {
			return nil, fmt.Errorf("解析执行记录 %s 失败: %w", id, err)
		}
		if e.ID != id {
			return nil, fmt.Errorf("执行记录 %s 的文件名与 ID 不一致", id)
		}
		if e.Logs == nil {
			e.Logs = []ExecutionLog{}
		}
		s.byID[id] = &e
	}
	if err := s.cleanupExpired(time.Now()); err != nil {
		return nil, fmt.Errorf("清理过期执行记录失败: %w", err)
	}
	return s, nil
}

func cloneExecution(e *Execution) *Execution {
	if e == nil {
		return nil
	}
	out := *e
	out.Logs = append([]ExecutionLog{}, e.Logs...)
	if e.FinishedAt != nil {
		finished := *e.FinishedAt
		out.FinishedAt = &finished
	}
	return &out
}

func summarizeExecution(e *Execution) ExecutionSummary {
	return ExecutionSummary{
		ID:               e.ID,
		Owner:            e.Owner,
		ClientID:         e.ClientID,
		ClientName:       e.ClientName,
		ProjectID:        e.ProjectID,
		ProjectName:      e.ProjectName,
		AssignmentID:     e.AssignmentID,
		Source:           e.Source,
		Loops:            e.Loops,
		Status:           e.Status,
		Error:            e.Error,
		StartedAt:        e.StartedAt,
		FinishedAt:       e.FinishedAt,
		UpdatedAt:        e.UpdatedAt,
		LogCount:         len(e.Logs),
		CurrentCard:      e.CurrentCard,
		CurrentCardTotal: e.CurrentCardTotal,
		CurrentCommand:   e.CurrentCommand,
	}
}

// writeExecutionAtomic 先写同目录临时文件，再原子替换目标文件。
func writeExecutionAtomic(path string, e *Execution) error {
	b, err := json.MarshalIndent(e, "", "  ")
	if err != nil {
		return err
	}
	tmp, err := os.CreateTemp(filepath.Dir(path), ".execution-*.tmp")
	if err != nil {
		return err
	}
	tmpPath := tmp.Name()
	defer func() {
		_ = tmp.Close()
		_ = os.Remove(tmpPath)
	}()
	if _, err := tmp.Write(b); err != nil {
		return err
	}
	if err := tmp.Sync(); err != nil {
		return err
	}
	if err := tmp.Close(); err != nil {
		return err
	}
	if err := os.Chmod(tmpPath, 0o644); err != nil {
		return err
	}
	return os.Rename(tmpPath, path)
}

func (s *executionStore) saveLocked(e *Execution) error {
	return writeExecutionAtomic(filepath.Join(s.dir, e.ID+".json"), e)
}

func executionStartMatches(e *Execution, req executionStartRequest) bool {
	return e.ProjectID == req.ProjectID &&
		e.AssignmentID == req.AssignmentID &&
		e.Source == req.Source &&
		e.Loops == req.Loops
}

func (s *executionStore) forClient(id, clientID string) (*Execution, bool) {
	s.mu.RLock()
	defer s.mu.RUnlock()
	e, ok := s.byID[id]
	if !ok || e.ClientID != clientID {
		return nil, false
	}
	return cloneExecution(e), true
}

func (s *executionStore) start(id string, req executionStartRequest, meta executionMetadata) (*Execution, error) {
	s.mu.Lock()
	defer s.mu.Unlock()
	if existing, ok := s.byID[id]; ok {
		if existing.ClientID != meta.ClientID {
			return nil, errExecutionNotFound
		}
		if !executionStartMatches(existing, req) {
			return nil, errExecutionConflict
		}
		return cloneExecution(existing), nil
	}

	now := time.Now()
	e := &Execution{
		ID:           id,
		Owner:        meta.Owner,
		ClientID:     meta.ClientID,
		ClientName:   meta.ClientName,
		ProjectID:    req.ProjectID,
		ProjectName:  meta.ProjectName,
		AssignmentID: req.AssignmentID,
		Source:       req.Source,
		Loops:        req.Loops,
		Status:       "running",
		StartedAt:    now,
		UpdatedAt:    now,
		Logs:         []ExecutionLog{},
	}
	if err := s.saveLocked(e); err != nil {
		return nil, err
	}
	s.byID[id] = e
	return cloneExecution(e), nil
}

func sameExecutionLog(a, b ExecutionLog) bool {
	return a.Seq == b.Seq && a.Time.Equal(b.Time) && a.Message == b.Message
}

// appendLogs 只追加从下一序号开始的完整批次；已持久化的相同完整批次直接成功。
func (s *executionStore) appendLogs(id, clientID string, logs []ExecutionLog) (int, error) {
	s.mu.Lock()
	defer s.mu.Unlock()
	e, ok := s.byID[id]
	if !ok || e.ClientID != clientID {
		return 0, errExecutionNotFound
	}
	if executionFinished(e.Status) {
		// 执行已结束，忽略迟到日志，且不刷新 UpdatedAt，避免干扰保留期与清扫。
		return len(e.Logs), nil
	}
	current := len(e.Logs)
	if len(logs) == 0 {
		return current, nil
	}
	start := logs[0].Seq
	end := logs[len(logs)-1].Seq
	if end <= int64(current) {
		for _, entry := range logs {
			if entry.Seq < 1 || entry.Seq > int64(current) || !sameExecutionLog(e.Logs[entry.Seq-1], entry) {
				return 0, &executionSequenceError{Expected: int64(current + 1)}
			}
		}
		return current, nil
	}
	if start != int64(current+1) {
		return 0, &executionSequenceError{Expected: int64(current + 1)}
	}
	if current+len(logs) > maxExecutionLogs {
		return 0, errExecutionLogLimit
	}

	updated := cloneExecution(e)
	updated.Logs = append(updated.Logs, logs...)
	updateExecutionCurrentCard(updated, logs)
	updated.UpdatedAt = time.Now()
	if err := s.saveLocked(updated); err != nil {
		return 0, err
	}
	s.byID[id] = updated
	return len(updated.Logs), nil
}

func executionFinished(status string) bool {
	return status == "completed" || status == "failed" || status == "canceled"
}

var executionCardLogPattern = regexp.MustCompile(`^\[卡片\s+(\d+)/(\d+)\]\s*(.*)$`)

// updateExecutionCurrentCard 从最新上报日志提取卡片号与命令。
// 卡片号放在日志文本中而不是新增上报协议字段，旧服务端可直接展示，旧客户端也能被新服务端兼容。
func updateExecutionCurrentCard(e *Execution, logs []ExecutionLog) {
	for _, entry := range logs {
		matches := executionCardLogPattern.FindStringSubmatch(entry.Message)
		if matches == nil {
			continue
		}
		card, cardErr := strconv.Atoi(matches[1])
		total, totalErr := strconv.Atoi(matches[2])
		if cardErr != nil || totalErr != nil || card < 1 || total < 1 {
			continue
		}
		e.CurrentCard = card
		e.CurrentCardTotal = total
		e.CurrentCommand = strings.TrimSpace(matches[3])
	}
}

func (s *executionStore) setStatus(id, clientID, status, errorMessage string) (*Execution, error) {
	s.mu.Lock()
	defer s.mu.Unlock()
	e, ok := s.byID[id]
	if !ok || e.ClientID != clientID {
		return nil, errExecutionNotFound
	}
	if executionFinished(e.Status) {
		return nil, errExecutionConflict
	}
	if e.Status == status && e.Error == errorMessage {
		return cloneExecution(e), nil
	}
	updated := cloneExecution(e)
	updated.Status = status
	updated.Error = errorMessage
	updated.FinishedAt = nil
	updated.UpdatedAt = time.Now()
	if err := s.saveLocked(updated); err != nil {
		return nil, err
	}
	s.byID[id] = updated
	return cloneExecution(updated), nil
}

func (s *executionStore) finish(id, clientID, status, errorMessage string) (*Execution, error) {
	s.mu.Lock()
	defer s.mu.Unlock()
	e, ok := s.byID[id]
	if !ok || e.ClientID != clientID {
		return nil, errExecutionNotFound
	}
	if executionFinished(e.Status) {
		if e.Status == status && e.Error == errorMessage {
			return cloneExecution(e), nil
		}
		return nil, errExecutionConflict
	}

	updated := cloneExecution(e)
	now := time.Now()
	updated.Status = status
	updated.Error = errorMessage
	updated.FinishedAt = &now
	updated.UpdatedAt = now
	if err := s.saveLocked(updated); err != nil {
		return nil, err
	}
	s.byID[id] = updated
	return cloneExecution(updated), nil
}

// cancel 由管理员手动结束执行，不校验客户端归属；已结束的执行幂等返回。
func (s *executionStore) cancel(id string) (*Execution, error) {
	s.mu.Lock()
	defer s.mu.Unlock()
	e, ok := s.byID[id]
	if !ok {
		return nil, errExecutionNotFound
	}
	if executionFinished(e.Status) {
		return cloneExecution(e), nil
	}
	updated := cloneExecution(e)
	now := time.Now()
	updated.Status = "canceled"
	updated.Error = "用户手动结束"
	updated.FinishedAt = &now
	updated.UpdatedAt = now
	if err := s.saveLocked(updated); err != nil {
		return nil, err
	}
	s.byID[id] = updated
	return cloneExecution(updated), nil
}

// activeClients 返回近期仍在执行的客户端及其任务类型标签。
// 只要存在 running/waiting_review 且近期有更新的执行记录就算任务中，
// 这样即使是还没上报活动状态的旧客户端也能正确显示。
func (s *executionStore) activeClients(since time.Time) map[string]string {
	s.mu.RLock()
	defer s.mu.RUnlock()

	out := map[string]string{}
	for _, e := range s.byID {
		if e.Status != "running" && e.Status != "waiting_review" {
			continue
		}
		if e.ClientID == "" || e.UpdatedAt.Before(since) {
			continue
		}
		if _, ok := out[e.ClientID]; ok {
			continue
		}
		if e.Source == "remote" {
			out[e.ClientID] = "自动化任务中"
		} else {
			out[e.ClientID] = "人工任务中"
		}
	}
	return out
}

func (s *executionStore) list(filter executionListFilter, page, pageSize int) ([]ExecutionSummary, int) {
	s.mu.RLock()
	defer s.mu.RUnlock()
	matched := make([]*Execution, 0)
	for _, e := range s.byID {
		if !filter.Admin && e.Owner != filter.Owner {
			continue
		}
		if filter.Status != "" && e.Status != filter.Status {
			continue
		}
		if filter.Source != "" && e.Source != filter.Source {
			continue
		}
		if filter.ClientID != "" && e.ClientID != filter.ClientID {
			continue
		}
		if filter.ProjectID != "" && e.ProjectID != filter.ProjectID {
			continue
		}
		if filter.From != nil && e.StartedAt.Before(*filter.From) {
			continue
		}
		if filter.To != nil && e.StartedAt.After(*filter.To) {
			continue
		}
		matched = append(matched, e)
	}
	sort.Slice(matched, func(i, j int) bool {
		if matched[i].StartedAt.Equal(matched[j].StartedAt) {
			return matched[i].ID < matched[j].ID
		}
		return matched[i].StartedAt.After(matched[j].StartedAt)
	})
	total := len(matched)
	// 用 int64 计算偏移：page 即使被放大也不会溢出成负数导致切片越界 panic。
	start64 := int64(page-1) * int64(pageSize)
	if start64 >= int64(total) {
		return []ExecutionSummary{}, total
	}
	start := int(start64)
	end := start + pageSize
	if end > total {
		end = total
	}
	out := make([]ExecutionSummary, 0, end-start)
	for _, e := range matched[start:end] {
		out = append(out, summarizeExecution(e))
	}
	return out, total
}

func (s *executionStore) detail(id, owner string, admin bool, afterSeq int64) (*Execution, int, bool, int64, bool) {
	s.mu.RLock()
	defer s.mu.RUnlock()
	e, ok := s.byID[id]
	if !ok || (!admin && e.Owner != owner) {
		return nil, 0, false, afterSeq, false
	}
	out := *e
	if e.FinishedAt != nil {
		finished := *e.FinishedAt
		out.FinishedAt = &finished
	}
	total := len(e.Logs)
	start := sort.Search(len(e.Logs), func(i int) bool { return e.Logs[i].Seq > afterSeq })
	end := start + executionLogPageSize
	if end > len(e.Logs) {
		end = len(e.Logs)
	}
	out.Logs = append([]ExecutionLog{}, e.Logs[start:end]...)
	hasMore := end < len(e.Logs)
	nextAfterSeq := afterSeq
	if len(out.Logs) > 0 {
		nextAfterSeq = out.Logs[len(out.Logs)-1].Seq
	}
	return &out, total, hasMore, nextAfterSeq, true
}

// cleanupExpired 按 UpdatedAt 清理到期记录；文件删除成功后才移除内存索引。
func (s *executionStore) cleanupExpired(now time.Time) error {
	cutoff := now.AddDate(0, 0, -s.retentionDays)
	s.mu.Lock()
	defer s.mu.Unlock()
	ids := make([]string, 0, len(s.byID))
	for id := range s.byID {
		ids = append(ids, id)
	}
	sort.Strings(ids)
	for _, id := range ids {
		e := s.byID[id]
		if !e.UpdatedAt.Before(cutoff) {
			continue
		}
		if err := os.Remove(filepath.Join(s.dir, id+".json")); err != nil && !errors.Is(err, os.ErrNotExist) {
			return err
		}
		delete(s.byID, id)
	}
	return nil
}

// runRetentionCleaner 启动后的首次清理由 newExecutionStore 完成，此后每小时清理。
func (s *executionStore) runRetentionCleaner() {
	ticker := time.NewTicker(time.Hour)
	defer ticker.Stop()
	for range ticker.C {
		if err := s.cleanupExpired(time.Now()); err != nil {
			log.Printf("清理过期执行记录失败: %v", err)
		}
	}
}

// cleanupStale 结束“长时间无日志更新且所属客户端已离线”的运行中执行，
// 避免客户端崩溃 / 服务端重启后任务永久卡在“执行中”。
// offline 由调用方在执行锁之外预先快照（基于客户端最后心跳），避免跨锁顺序问题。
func (s *executionStore) cleanupStale(now time.Time, offline map[string]bool) int {
	cutoff := now.Add(-staleExecutionThreshold)
	s.mu.Lock()
	defer s.mu.Unlock()
	count := 0
	for _, e := range s.byID {
		if executionFinished(e.Status) {
			continue
		}
		if e.UpdatedAt.After(cutoff) {
			continue // 近期有日志更新，仍在正常运行
		}
		state, known := offline[e.ClientID]
		if known && !state {
			continue // 明确在线：可能是长等待步骤，不误杀
		}
		// 客户端记录不存在（7 天未上线被清理，或服务停机过久）时按离线处理，
		// 否则这类执行会永远停在“执行中”直到保留期把它删掉。
		updated := cloneExecution(e)
		finished := now
		updated.Status = "failed"
		updated.Error = "任务长时间无进度且客户端已离线，已自动结束"
		updated.FinishedAt = &finished
		updated.UpdatedAt = now
		if err := s.saveLocked(updated); err != nil {
			log.Printf("自动结束卡死执行 %s 失败: %v", e.ID, err)
			continue
		}
		s.byID[e.ID] = updated
		count++
		log.Printf("已自动结束卡死的执行 %s（项目 %s，客户端 %s）", e.ID, e.ProjectName, e.ClientName)
	}
	return count
}

// runStaleSweeper 启动后先等待一段宽限期，让仍在线的客户端重新心跳，
// 避免误杀刚被服务端重启打断的正常任务；此后周期性清扫。
func (s *executionStore) runStaleSweeper(loadOffline func() map[string]bool) {
	timer := time.NewTimer(staleStartupGrace)
	defer timer.Stop()
	<-timer.C
	ticker := time.NewTicker(staleSweepInterval)
	defer ticker.Stop()
	for {
		s.cleanupStale(time.Now(), loadOffline())
		<-ticker.C
	}
}

// assignmentForClient 校验任务确实属于该客户端和项目；已拒绝任务不能开始执行。
func (s *Store) assignmentForClient(id, clientID, projectID string) (Assignment, bool) {
	s.mu.Lock()
	defer s.mu.Unlock()
	for _, a := range s.state.Assignments {
		if a.ID == id && a.ClientID == clientID && a.ProjectID == projectID && a.Status != "declined" {
			return *a, true
		}
	}
	return Assignment{}, false
}

func (s *Store) clientSnapshot(id string) (Client, bool) {
	s.mu.Lock()
	defer s.mu.Unlock()
	for _, c := range s.state.Clients {
		if c.ID == id {
			return *c, true
		}
	}
	return Client{}, false
}

// offlineClientIDs 返回当前判定为离线的客户端 ID 集合（最后心跳超过 90 秒）。
// 用于执行记录的卡死清扫，在执行锁之外预先快照，避免跨锁顺序问题。
func (s *Store) offlineClientIDs(now time.Time) map[string]bool {
	s.mu.Lock()
	defer s.mu.Unlock()
	out := make(map[string]bool)
	for _, c := range s.state.Clients {
		if now.Sub(c.LastSeen) >= 90*time.Second {
			out[c.ID] = true
		}
	}
	return out
}

// decodeExecutionRequest 对所有客户端执行接口统一限制请求体为 256KB。
func decodeExecutionRequest(w http.ResponseWriter, r *http.Request, dst any) bool {
	r.Body = http.MaxBytesReader(w, r.Body, maxExecutionBodyBytes)
	dec := json.NewDecoder(r.Body)
	if err := dec.Decode(dst); err != nil {
		var maxBytesErr *http.MaxBytesError
		if errors.As(err, &maxBytesErr) {
			writeJSON(w, http.StatusRequestEntityTooLarge, map[string]any{"error": "请求体不能超过 256KB"})
		} else {
			writeJSON(w, http.StatusBadRequest, map[string]any{"error": "请求格式不正确"})
		}
		return false
	}
	if err := dec.Decode(&struct{}{}); err != io.EOF {
		var maxBytesErr *http.MaxBytesError
		if errors.As(err, &maxBytesErr) {
			writeJSON(w, http.StatusRequestEntityTooLarge, map[string]any{"error": "请求体不能超过 256KB"})
		} else {
			writeJSON(w, http.StatusBadRequest, map[string]any{"error": "请求格式不正确"})
		}
		return false
	}
	return true
}

func writeExecutionError(w http.ResponseWriter, err error) {
	var seqErr *executionSequenceError
	switch {
	case errors.Is(err, errExecutionNotFound):
		writeJSON(w, http.StatusNotFound, map[string]any{"error": err.Error()})
	case errors.As(err, &seqErr):
		writeJSON(w, http.StatusConflict, map[string]any{"error": seqErr.Error(), "expectedSeq": seqErr.Expected})
	case errors.Is(err, errExecutionConflict):
		writeJSON(w, http.StatusConflict, map[string]any{"error": err.Error()})
	case errors.Is(err, errExecutionLogLimit):
		writeJSON(w, http.StatusConflict, map[string]any{"error": err.Error()})
	default:
		log.Printf("保存执行记录失败: %v", err)
		writeJSON(w, http.StatusInternalServerError, map[string]any{"error": "保存执行记录失败"})
	}
}

func (a *App) handleClientStartExecution(w http.ResponseWriter, r *http.Request) {
	id := r.PathValue("id")
	if !validExecutionID(id) {
		writeJSON(w, http.StatusBadRequest, map[string]any{"error": "执行 ID 必须为 16-64 位字母、数字、下划线或连字符"})
		return
	}
	var req executionStartRequest
	if !decodeExecutionRequest(w, r, &req) {
		return
	}
	req.ProjectID = strings.TrimSpace(req.ProjectID)
	req.AssignmentID = strings.TrimSpace(req.AssignmentID)
	req.Source = strings.TrimSpace(req.Source)
	if req.ProjectID == "" {
		writeJSON(w, http.StatusBadRequest, map[string]any{"error": "projectId 不能为空"})
		return
	}
	if req.Loops < 1 {
		req.Loops = 1
	} else if req.Loops > 999 {
		req.Loops = 999
	}
	clientID, owner, admin, ok := a.clientActor(r)
	if !ok {
		writeJSON(w, http.StatusUnauthorized, map[string]any{"error": "token 无效"})
		return
	}

	// 已存在的相同开始请求直接幂等返回，即使项目或任务随后被删除也不影响重试。
	if existing, ok := a.executions.forClient(id, clientID); ok {
		if !executionStartMatches(existing, req) {
			writeJSON(w, http.StatusConflict, map[string]any{"error": "该执行 ID 已用于其他开始请求"})
			return
		}
		writeJSON(w, http.StatusOK, existing)
		return
	}
	project, ok := a.store.projectForClient(req.ProjectID, clientID, owner, admin)
	if !ok {
		writeJSON(w, http.StatusNotFound, map[string]any{"error": "项目不存在"})
		return
	}
	if req.AssignmentID != "" {
		if _, ok := a.store.assignmentForClient(req.AssignmentID, clientID, req.ProjectID); !ok {
			writeJSON(w, http.StatusNotFound, map[string]any{"error": "任务不存在或不属于该客户端项目"})
			return
		}
	}
	client, ok := a.store.clientSnapshot(clientID)
	if !ok {
		writeJSON(w, http.StatusNotFound, map[string]any{"error": "客户端不存在"})
		return
	}
	e, err := a.executions.start(id, req, executionMetadata{
		Owner:       owner,
		ClientID:    clientID,
		ClientName:  client.Name,
		ProjectName: project.Name,
	})
	if err != nil {
		writeExecutionError(w, err)
		return
	}
	writeJSON(w, http.StatusOK, e)
}

func (a *App) handleClientExecutionLogs(w http.ResponseWriter, r *http.Request) {
	id := r.PathValue("id")
	if !validExecutionID(id) {
		writeJSON(w, http.StatusBadRequest, map[string]any{"error": "执行 ID 不合法"})
		return
	}
	var req struct {
		Logs []ExecutionLog `json:"logs"`
	}
	if !decodeExecutionRequest(w, r, &req) {
		return
	}
	if len(req.Logs) > maxExecutionLogsPerBatch {
		writeJSON(w, http.StatusBadRequest, map[string]any{"error": "每批最多上报 50 条日志"})
		return
	}
	for i, entry := range req.Logs {
		if len(entry.Message) > maxExecutionLogMessageBytes {
			writeJSON(w, http.StatusBadRequest, map[string]any{"error": "单条日志不能超过 4KB"})
			return
		}
		if entry.Seq < 1 || (i > 0 && entry.Seq != req.Logs[i-1].Seq+1) {
			writeJSON(w, http.StatusBadRequest, map[string]any{"error": "批内日志序号必须从 1 开始连续递增"})
			return
		}
	}
	clientID, _, _, ok := a.clientActor(r)
	if !ok {
		writeJSON(w, http.StatusUnauthorized, map[string]any{"error": "token 无效"})
		return
	}
	count, err := a.executions.appendLogs(id, clientID, req.Logs)
	if err != nil {
		writeExecutionError(w, err)
		return
	}
	writeJSON(w, http.StatusOK, map[string]any{"ok": true, "logCount": count, "nextSeq": count + 1})
}

func (a *App) handleClientUpdateExecutionStatus(w http.ResponseWriter, r *http.Request) {
	id := r.PathValue("id")
	if !validExecutionID(id) {
		writeJSON(w, http.StatusBadRequest, map[string]any{"error": "执行 ID 不合法"})
		return
	}
	var req struct {
		Status string `json:"status"`
		Error  string `json:"error"`
	}
	if !decodeExecutionRequest(w, r, &req) {
		return
	}
	status := strings.ToLower(strings.TrimSpace(req.Status))
	if status != "running" && status != "waiting_review" {
		writeJSON(w, http.StatusBadRequest, map[string]any{"error": "status 只能为 running/waiting_review"})
		return
	}
	clientID, _, _, ok := a.clientActor(r)
	if !ok {
		writeJSON(w, http.StatusUnauthorized, map[string]any{"error": "token 无效"})
		return
	}
	e, err := a.executions.setStatus(id, clientID, status, req.Error)
	if err != nil {
		writeExecutionError(w, err)
		return
	}
	writeJSON(w, http.StatusOK, e)
}

func (a *App) handleClientFinishExecution(w http.ResponseWriter, r *http.Request) {
	id := r.PathValue("id")
	if !validExecutionID(id) {
		writeJSON(w, http.StatusBadRequest, map[string]any{"error": "执行 ID 不合法"})
		return
	}
	var req struct {
		Status string `json:"status"`
		Error  string `json:"error"`
	}
	if !decodeExecutionRequest(w, r, &req) {
		return
	}
	status := strings.ToLower(strings.TrimSpace(req.Status))
	if !executionFinished(status) {
		writeJSON(w, http.StatusBadRequest, map[string]any{"error": "status 只能为 completed/failed/canceled"})
		return
	}
	clientID, _, _, ok := a.clientActor(r)
	if !ok {
		writeJSON(w, http.StatusUnauthorized, map[string]any{"error": "token 无效"})
		return
	}
	e, err := a.executions.finish(id, clientID, status, req.Error)
	if err != nil {
		writeExecutionError(w, err)
		return
	}
	writeJSON(w, http.StatusOK, e)
}

// handleCancelExecution 管理员手动结束执行（不校验客户端归属）。
func (a *App) handleCancelExecution(w http.ResponseWriter, r *http.Request) {
	id := r.PathValue("id")
	if !validExecutionID(id) {
		writeJSON(w, http.StatusBadRequest, map[string]any{"error": "执行 ID 不合法"})
		return
	}
	e, err := a.executions.cancel(id)
	if err != nil {
		writeExecutionError(w, err)
		return
	}
	writeJSON(w, http.StatusOK, e)
}

func parseExecutionTime(raw string, endOfDay bool) (time.Time, error) {
	if t, err := time.Parse(time.RFC3339, raw); err == nil {
		return t, nil
	}
	if t, err := time.Parse("2006-01-02", raw); err == nil {
		if endOfDay {
			t = t.Add(24*time.Hour - time.Nanosecond)
		}
		return t, nil
	}
	return time.Time{}, errors.New("时间必须为 RFC3339 或 YYYY-MM-DD 格式")
}

func parsePositiveQueryInt(r *http.Request, name string, defaultValue, maximum int) (int, error) {
	raw := strings.TrimSpace(r.URL.Query().Get(name))
	if raw == "" {
		return defaultValue, nil
	}
	value, err := strconv.Atoi(raw)
	if err != nil || value < 1 {
		return 0, fmt.Errorf("%s 必须为正整数", name)
	}
	if maximum > 0 && value > maximum {
		value = maximum
	}
	return value, nil
}

// handleIncidents 异常分析与恢复：聚合最近失败执行，分类并给出恢复建议，供高级页面板展示。
func (a *App) handleIncidents(w http.ResponseWriter, r *http.Request) {
	limit := 50
	summary, entries := a.analyzeIncidents(limit)
	writeJSON(w, http.StatusOK, map[string]any{
		"summary": summary,
		"entries": entries,
	})
}

func (a *App) handleListExecutions(w http.ResponseWriter, r *http.Request) {
	page, err := parsePositiveQueryInt(r, "page", 1, 100000)
	if err != nil {
		writeJSON(w, http.StatusBadRequest, map[string]any{"error": err.Error()})
		return
	}
	pageSize, err := parsePositiveQueryInt(r, "pageSize", 20, 100)
	if err != nil {
		writeJSON(w, http.StatusBadRequest, map[string]any{"error": err.Error()})
		return
	}
	filter := executionListFilter{
		Status:    strings.ToLower(strings.TrimSpace(r.URL.Query().Get("status"))),
		Source:    strings.TrimSpace(r.URL.Query().Get("source")),
		ClientID:  strings.TrimSpace(r.URL.Query().Get("clientId")),
		ProjectID: strings.TrimSpace(r.URL.Query().Get("projectId")),
		Owner:     a.currentUsername(r),
		Admin:     a.isAdmin(r),
	}
	if raw := strings.TrimSpace(r.URL.Query().Get("from")); raw != "" {
		t, err := parseExecutionTime(raw, false)
		if err != nil {
			writeJSON(w, http.StatusBadRequest, map[string]any{"error": "from " + err.Error()})
			return
		}
		filter.From = &t
	}
	if raw := strings.TrimSpace(r.URL.Query().Get("to")); raw != "" {
		t, err := parseExecutionTime(raw, true)
		if err != nil {
			writeJSON(w, http.StatusBadRequest, map[string]any{"error": "to " + err.Error()})
			return
		}
		filter.To = &t
	}
	executions, total := a.executions.list(filter, page, pageSize)
	writeJSON(w, http.StatusOK, map[string]any{
		"executions":    executions,
		"total":         total,
		"page":          page,
		"pageSize":      pageSize,
		"retentionDays": a.executions.retentionDays,
	})
}

func (a *App) handleGetExecution(w http.ResponseWriter, r *http.Request) {
	id := r.PathValue("id")
	if !validExecutionID(id) {
		writeJSON(w, http.StatusBadRequest, map[string]any{"error": "执行 ID 不合法"})
		return
	}
	var afterSeq int64
	if raw := strings.TrimSpace(r.URL.Query().Get("afterSeq")); raw != "" {
		value, err := strconv.ParseInt(raw, 10, 64)
		if err != nil || value < 0 {
			writeJSON(w, http.StatusBadRequest, map[string]any{"error": "afterSeq 必须为非负整数"})
			return
		}
		afterSeq = value
	}
	e, total, hasMore, nextAfterSeq, ok := a.executions.detail(id, a.currentUsername(r), a.isAdmin(r), afterSeq)
	if !ok {
		writeJSON(w, http.StatusNotFound, map[string]any{"error": "执行记录不存在"})
		return
	}
	writeJSON(w, http.StatusOK, map[string]any{
		"execution":    e,
		"logCount":     total,
		"hasMore":      hasMore,
		"nextAfterSeq": nextAfterSeq,
	})
}
