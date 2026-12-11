package main

import (
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

func TestLogStoreAppendAndList(t *testing.T) {
	dir := t.TempDir()
	s, err := newLogStore(dir)
	if err != nil {
		t.Fatalf("newLogStore: %v", err)
	}
	s.Append("info", "system", "系统", "启动", "", "")
	s.Append("warn", "client", "c1", "离线", "id1", "c1")
	s.Append("info", "client", "c1", "上线", "id1", "c1")

	// 默认无分类筛选 = 全部（系统+客户端），最新在前
	items, total := s.List(logFilter{Page: 1, PageSize: 10})
	if total != 3 {
		t.Fatalf("total=%d, want 3", total)
	}
	if items[0].Message != "上线" || items[2].Message != "启动" {
		t.Fatalf("order wrong: %s ... %s", items[0].Message, items[2].Message)
	}

	_, total = s.List(logFilter{Category: "system", Page: 1, PageSize: 10})
	if total != 1 {
		t.Fatalf("category system total=%d, want 1", total)
	}
	_, total = s.List(logFilter{Level: "warn", Page: 1, PageSize: 10})
	if total != 1 {
		t.Fatalf("level warn total=%d, want 1", total)
	}
	_, total = s.List(logFilter{ClientID: "id1", Page: 1, PageSize: 10})
	if total != 2 {
		t.Fatalf("clientId total=%d, want 2", total)
	}
	_, total = s.List(logFilter{Q: "离", Page: 1, PageSize: 10})
	if total != 1 {
		t.Fatalf("q total=%d, want 1", total)
	}
}

func TestLogStorePagination(t *testing.T) {
	dir := t.TempDir()
	s, err := newLogStore(dir)
	if err != nil {
		t.Fatal(err)
	}
	for i := 0; i < 25; i++ {
		s.Append("info", "system", "系统", "msg", "", "")
	}
	items, total := s.List(logFilter{Page: 1, PageSize: 10})
	if total != 25 || len(items) != 10 {
		t.Fatalf("page1 total=%d len=%d", total, len(items))
	}
	items, _ = s.List(logFilter{Page: 3, PageSize: 10})
	if len(items) != 5 {
		t.Fatalf("page3 len=%d, want 5", len(items))
	}
	items, total = s.List(logFilter{Page: 99, PageSize: 10})
	if len(items) != 0 || total != 25 {
		t.Fatalf("out-of-range page len=%d total=%d", len(items), total)
	}
}

func TestLogStorePersistence(t *testing.T) {
	dir := t.TempDir()
	s, err := newLogStore(dir)
	if err != nil {
		t.Fatal(err)
	}
	s.Append("info", "system", "系统", "启动 v1", "", "")
	s.Append("warn", "client", "c", "心跳", "id", "c")

	s2, err := newLogStore(dir)
	if err != nil {
		t.Fatalf("reload: %v", err)
	}
	_, total := s2.List(logFilter{Page: 1, PageSize: 10})
	if total != 2 {
		t.Fatalf("persisted total=%d, want 2", total)
	}
	if _, err := os.Stat(filepath.Join(dir, "logs.jsonl")); err != nil {
		t.Fatalf("logs.jsonl missing: %v", err)
	}
}

func TestLogStoreCleanupExpired(t *testing.T) {
	dir := t.TempDir()
	s, err := newLogStore(dir)
	if err != nil {
		t.Fatal(err)
	}
	now := time.Now()
	s.Append("info", "system", "系统", "old1", "", "")
	s.Append("info", "system", "系统", "old2", "", "")
	s.Append("info", "system", "系统", "new1", "", "")

	// 把前两条回填为 40 天前（超过默认 30 天保留期）
	s.mu.Lock()
	s.entries[0].Time = now.AddDate(0, 0, -40)
	s.entries[1].Time = now.AddDate(0, 0, -40)
	s.mu.Unlock()

	if err := s.cleanupExpired(now); err != nil {
		t.Fatalf("cleanup: %v", err)
	}
	_, total := s.List(logFilter{Page: 1, PageSize: 10})
	if total != 1 {
		t.Fatalf("after cleanup total=%d, want 1", total)
	}

	b, err := os.ReadFile(filepath.Join(dir, "logs.jsonl"))
	if err != nil {
		t.Fatalf("read file: %v", err)
	}
	lines := 0
	for _, ch := range b {
		if ch == '\n' {
			lines++
		}
	}
	if lines != 1 {
		t.Fatalf("rewritten file lines=%d, want 1", lines)
	}
}

func TestClientPresenceLoggedOnceAcrossRestart(t *testing.T) {
	env := newExecutionTestEnv(t)
	logs, err := newLogStore(t.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	env.app.logs = logs
	client := &Client{
		ID: "presence-client", Name: "测试终端", LastIP: "127.0.0.1", Version: "1.0",
		LastSeen: time.Now().Add(-3 * time.Minute),
	}
	env.app.store.state.Clients = append(env.app.store.state.Clients, client)
	presenceLogs := func() []LogEntry {
		items, _ := env.app.logs.List(logFilter{Category: "client", ClientID: client.ID, Page: 1, PageSize: 20})
		return items
	}

	env.app.onClientOnline(client)
	env.app.onClientOnline(client)
	if got := len(presenceLogs()); got != 1 {
		t.Fatalf("重复上线日志 = %d，期望 1", got)
	}
	env.app.checkOfflineClients()
	env.app.checkOfflineClients()
	if got := len(presenceLogs()); got != 2 {
		t.Fatalf("重复离线日志 = %d，期望总计 2", got)
	}

	// 模拟服务重启：从历史日志恢复“已离线”，不能再次写同一段离线。
	restarted := &App{store: env.app.store, logs: env.app.logs, offlineNotified: make(map[string]bool)}
	restarted.restoreClientPresence()
	restarted.checkOfflineClients()
	if got := len(presenceLogs()); got != 2 {
		t.Fatalf("重启后重复离线日志 = %d，期望总计 2", got)
	}
	restarted.onClientOnline(client)
	restarted.onClientOnline(client)
	if got := len(presenceLogs()); got != 3 {
		t.Fatalf("恢复上线应只新增一次，当前总计 %d", got)
	}

	// 已在线状态再次重启或注册，不重复记录上线。
	secondRestart := &App{store: env.app.store, logs: env.app.logs, offlineNotified: make(map[string]bool)}
	secondRestart.restoreClientPresence()
	secondRestart.onClientOnline(client)
	items := presenceLogs()
	if len(items) != 3 || !strings.HasPrefix(items[0].Message, "客户端上线") || !strings.HasPrefix(items[1].Message, "客户端离线") || !strings.HasPrefix(items[2].Message, "客户端上线") {
		t.Fatalf("上下线日志顺序不正确: %+v", items)
	}
}
