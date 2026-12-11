package main

import (
	"bufio"
	"encoding/json"
	"net/http"
	"os"
	"path/filepath"
	"strconv"
	"strings"
	"sync"
	"sync/atomic"
	"time"
)

const (
	defaultLogRetentionDays = 30
	maxLogBufferEntries     = 10000
	maxLogListPageSize      = 200
	defaultLogPageSize      = 50
)

// LogCategory: system=系统日志，client=客户端日常上报（非项目执行类）。
// 执行类日志已由执行记录面板承载，不进入日志中心，避免重复。
type LogEntry struct {
	ID         int64     `json:"id"`
	Time       time.Time `json:"time"`
	Level      string    `json:"level"`    // info / warn / error
	Category   string    `json:"category"` // system / client
	Source     string    `json:"source"`   // 来源：客户端名称或“系统”
	Message    string    `json:"message"`
	ClientID   string    `json:"clientId,omitempty"`
	ClientName string    `json:"clientName,omitempty"`
}

type logStore struct {
	mu            sync.Mutex
	writeMu       sync.Mutex
	path          string
	retentionDays int
	entries       []LogEntry // 按时间升序，最新在末尾；最多保留 maxLogBufferEntries 条
	seq           int64
}

type logFilter struct {
	Category string // 空 = 全部（系统+客户端）
	Level    string
	ClientID string
	Source   string // 对来源/客户端名做子串匹配
	Q        string // 对消息做子串匹配
	From     *time.Time
	To       *time.Time
	Page     int
	PageSize int
}

func logRetentionDays() int {
	if raw := strings.TrimSpace(os.Getenv("LITEMIND_LOG_RETENTION_DAYS")); raw != "" {
		if days, err := strconv.Atoi(raw); err == nil && days > 0 {
			return days
		}
	}
	return defaultLogRetentionDays
}

func newLogStore(dataDir string) (*logStore, error) {
	if err := os.MkdirAll(dataDir, 0o755); err != nil {
		return nil, err
	}
	s := &logStore{
		path:          filepath.Join(dataDir, "logs.jsonl"),
		retentionDays: logRetentionDays(),
		entries:       make([]LogEntry, 0, 1024),
	}
	if err := s.load(); err != nil {
		return nil, err
	}
	return s, nil
}

// load 从 logs.jsonl 读取最近 maxLogBufferEntries 条到内存，并把序号推进到最大值。
func (s *logStore) load() error {
	f, err := os.Open(s.path)
	if err != nil {
		if os.IsNotExist(err) {
			return nil
		}
		return err
	}
	defer f.Close()

	sc := bufio.NewScanner(f)
	sc.Buffer(make([]byte, 0, 64*1024), 1024*1024)
	for sc.Scan() {
		line := strings.TrimSpace(sc.Text())
		if line == "" {
			continue
		}
		var e LogEntry
		if err := json.Unmarshal([]byte(line), &e); err != nil {
			// 跳过损坏行，不影响整体加载
			continue
		}
		s.entries = append(s.entries, e)
		if e.ID > s.seq {
			s.seq = e.ID
		}
	}
	if err := sc.Err(); err != nil {
		return err
	}
	if len(s.entries) > maxLogBufferEntries {
		s.entries = s.entries[len(s.entries)-maxLogBufferEntries:]
	}
	return nil
}

func (s *logStore) Append(level, category, source, message, clientID, clientName string) {
	message = strings.TrimSpace(message)
	if message == "" {
		return
	}
	category = strings.TrimSpace(category)
	if category == "" {
		category = "system"
	}
	level = strings.TrimSpace(level)
	if level == "" {
		level = "info"
	}
	e := LogEntry{
		ID:         atomic.AddInt64(&s.seq, 1),
		Time:       time.Now(),
		Level:      level,
		Category:   category,
		Source:     source,
		Message:    message,
		ClientID:   clientID,
		ClientName: clientName,
	}

	s.mu.Lock()
	s.entries = append(s.entries, e)
	if len(s.entries) > maxLogBufferEntries {
		s.entries = s.entries[len(s.entries)-maxLogBufferEntries:]
	}
	s.mu.Unlock()

	// 落盘失败不影响内存日志，避免 I/O 抖动扩散到调用方。
	if b, err := json.Marshal(e); err == nil {
		b = append(b, '\n')
		_ = s.appendFile(b)
	}
}

func (s *logStore) appendFile(b []byte) error {
	s.writeMu.Lock()
	defer s.writeMu.Unlock()
	f, err := os.OpenFile(s.path, os.O_APPEND|os.O_CREATE|os.O_WRONLY, 0o644)
	if err != nil {
		return err
	}
	defer f.Close()
	_, err = f.Write(b)
	return err
}

// List 按筛选条件返回最新在前的分页结果，以及匹配总数。
func (s *logStore) List(f logFilter) ([]LogEntry, int) {
	if f.Page < 1 {
		f.Page = 1
	}
	if f.PageSize < 1 || f.PageSize > maxLogListPageSize {
		f.PageSize = defaultLogPageSize
	}
	q := strings.ToLower(strings.TrimSpace(f.Q))
	src := strings.ToLower(strings.TrimSpace(f.Source))

	s.mu.Lock()
	matched := make([]LogEntry, 0)
	for i := len(s.entries) - 1; i >= 0; i-- {
		e := s.entries[i]
		if f.Category != "" && e.Category != f.Category {
			continue
		}
		if f.Level != "" && e.Level != f.Level {
			continue
		}
		if f.ClientID != "" && e.ClientID != f.ClientID {
			continue
		}
		if f.From != nil && e.Time.Before(*f.From) {
			continue
		}
		if f.To != nil && e.Time.After(*f.To) {
			continue
		}
		if q != "" && !strings.Contains(strings.ToLower(e.Message), q) {
			continue
		}
		if src != "" && !strings.Contains(strings.ToLower(e.Source+" "+e.ClientName), src) {
			continue
		}
		matched = append(matched, e)
	}
	s.mu.Unlock()

	total := len(matched)
	start := (f.Page - 1) * f.PageSize
	if start >= total {
		return []LogEntry{}, total
	}
	end := start + f.PageSize
	if end > total {
		end = total
	}
	return matched[start:end], total
}

// clientPresenceStates 返回每个客户端最近一次上下线记录，true 表示离线、false 表示在线。
// 用于服务重启后恢复状态，避免同一段离线被重复记录。
func (s *logStore) clientPresenceStates() map[string]bool {
	s.mu.Lock()
	defer s.mu.Unlock()
	states := make(map[string]bool)
	for i := len(s.entries) - 1; i >= 0; i-- {
		entry := s.entries[i]
		if entry.ClientID == "" {
			continue
		}
		if _, known := states[entry.ClientID]; known {
			continue
		}
		switch {
		case strings.HasPrefix(entry.Message, "客户端离线"):
			states[entry.ClientID] = true
		case strings.HasPrefix(entry.Message, "客户端上线"):
			states[entry.ClientID] = false
		}
	}
	return states
}

func (s *logStore) runRetentionCleaner() {
	ticker := time.NewTicker(24 * time.Hour)
	defer ticker.Stop()
	for range ticker.C {
		_ = s.cleanupExpired(time.Now())
	}
}

// cleanupExpired 删除超过保留期的日志，并把 logs.jsonl 重写为仅含保留条目。
func (s *logStore) cleanupExpired(now time.Time) error {
	cutoff := now.AddDate(0, 0, -s.retentionDays)

	s.mu.Lock()
	kept := make([]LogEntry, 0, len(s.entries))
	for _, e := range s.entries {
		if e.Time.After(cutoff) {
			kept = append(kept, e)
		}
	}
	s.entries = kept
	s.mu.Unlock()

	s.writeMu.Lock()
	defer s.writeMu.Unlock()

	tmp := s.path + ".tmp"
	f, err := os.Create(tmp)
	if err != nil {
		return err
	}
	enc := json.NewEncoder(f)
	for _, e := range kept {
		if err := enc.Encode(e); err != nil {
			_ = f.Close()
			_ = os.Remove(tmp)
			return err
		}
	}
	if err := f.Sync(); err != nil {
		_ = f.Close()
		_ = os.Remove(tmp)
		return err
	}
	if err := f.Close(); err != nil {
		_ = os.Remove(tmp)
		return err
	}
	return os.Rename(tmp, s.path)
}

func (a *App) handleListLogs(w http.ResponseWriter, r *http.Request) {
	q := r.URL.Query()
	page, _ := strconv.Atoi(q.Get("page"))
	pageSize, _ := strconv.Atoi(q.Get("pageSize"))
	if page < 1 {
		page = 1
	}
	if pageSize < 1 || pageSize > maxLogListPageSize {
		pageSize = defaultLogPageSize
	}
	f := logFilter{
		Category: q.Get("category"),
		Level:    q.Get("level"),
		ClientID: q.Get("clientId"),
		Source:   q.Get("source"),
		Q:        q.Get("q"),
		Page:     page,
		PageSize: pageSize,
	}
	if v := q.Get("from"); v != "" {
		if t, err := time.Parse(time.RFC3339, v); err == nil {
			f.From = &t
		}
	}
	if v := q.Get("to"); v != "" {
		if t, err := time.Parse(time.RFC3339, v); err == nil {
			f.To = &t
		}
	}
	items, total := a.logs.List(f)
	if items == nil {
		items = []LogEntry{}
	}
	writeJSON(w, http.StatusOK, map[string]any{
		"logs":          items,
		"total":         total,
		"page":          f.Page,
		"pageSize":      f.PageSize,
		"retentionDays": a.logs.retentionDays,
	})
}
