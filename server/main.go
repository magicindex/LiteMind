package main

import (
	"context"
	"crypto/rand"
	"crypto/sha256"
	"crypto/subtle"
	_ "embed"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"html"
	"log"
	"net"
	"net/http"
	"os"
	"path/filepath"
	"sort"
	"strings"
	"sync"
	"time"
)

var (
	// appVersion 可通过 go build -ldflags "-X main.appVersion=0.1.13" 注入
	appVersion   = "0.1.13"
	appAuthor    = "cyberzero"
	appLicense   = "GPL-3.0"
	appCopyright = "Copyright © 2026 cyberzero · 依据 GPL-3.0 许可分发"
)

// gatewayPrefix 是飞牛网关转发请求时使用的路径前缀。
// fnOS 网关会把 appname 的点替换成 dash，并附加 "-main" 后缀（基于 desktop_applaunchname）。
const gatewayPrefix = "/app/cyberzero-litemind-main"

// legacyGatewayPrefix 是 v0.1.12 及更早版本使用的点格式前缀，
// gatewayHandler 会同时识别这两种格式以保证平滑升级。
const legacyGatewayPrefix = "/app/cyberzero.litemind"

type gatewayContextKey struct{}

//go:embed web/index.html
var indexHTML []byte

//go:embed web/login.html
var loginHTML []byte

//go:embed web/editor.html
var editorHTML []byte

//go:embed web/setup.html
var setupHTML []byte

//go:embed web/icon.png
var iconPNG []byte

const forbiddenHTML = `<!DOCTYPE html>
<html lang="zh-CN"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
<title>需要管理员权限 - 弱机智能</title>
<style>
body{margin:0;min-height:100vh;display:grid;place-items:center;background:#f3f6f4;color:#14201a;font:14px/1.6 "PingFang SC","Microsoft YaHei",system-ui,sans-serif}
.card{max-width:420px;padding:28px 30px;background:#fff;border:1px solid #e1e8e4;border-radius:14px;text-align:center}
h1{margin:0 0 8px;font-size:17px}
p{margin:0;color:#66756d;font-size:13px}
</style></head>
<body><div class="card"><h1>需要管理员权限</h1><p>当前飞牛账号不是管理员，无法管理 LiteMind 终端与项目。请使用管理员账号登录飞牛后从桌面重新进入应用。</p></div></body></html>`

type Screen struct {
	Width    int     `json:"width"`
	Height   int     `json:"height"`
	DPIScale float64 `json:"dpiScale"`
}

type Client struct {
	ID        string    `json:"id"`
	Name      string    `json:"name"`
	Owner     string    `json:"owner"`
	Hostname  string    `json:"hostname"`
	OS        string    `json:"os"`
	Version   string    `json:"version"`
	Screen    Screen    `json:"screen"`
	Token     string    `json:"token"`
	LastIP    string    `json:"lastIp"`
	CreatedAt time.Time `json:"createdAt"`
	LastSeen  time.Time `json:"lastSeen"`
}

type Project struct {
	ID        string           `json:"id"`
	Name      string           `json:"name"`
	Owner     string           `json:"owner"`
	Steps     []map[string]any `json:"steps"`
	CreatedAt time.Time        `json:"createdAt"`
	UpdatedAt time.Time        `json:"updatedAt"`
}

type State struct {
	Clients     []*Client     `json:"clients"`
	Projects    []*Project    `json:"projects"`
	Assignments []*Assignment `json:"assignments"`
}

// Assignment 表示一次“发送到客户端”的任务，客户端确认后才执行。
type Assignment struct {
	ID          string    `json:"id"`
	ProjectID   string    `json:"projectId"`
	ProjectName string    `json:"projectName"`
	ClientID    string    `json:"clientId"`
	Loops       int       `json:"loops"`
	Status      string    `json:"status"`
	CreatedAt   time.Time `json:"createdAt"`
	UpdatedAt   time.Time `json:"updatedAt"`
}

type Store struct {
	mu    sync.Mutex
	path  string
	state State
}

func newStore(dataDir string) (*Store, error) {
	if err := os.MkdirAll(dataDir, 0o755); err != nil {
		return nil, err
	}
	s := &Store{path: filepath.Join(dataDir, "state.json")}
	b, err := os.ReadFile(s.path)
	if err == nil {
		if err := json.Unmarshal(b, &s.state); err != nil {
			return nil, fmt.Errorf("解析 state.json 失败: %w", err)
		}
	} else if !errors.Is(err, os.ErrNotExist) {
		return nil, err
	}
	if s.state.Clients == nil {
		s.state.Clients = []*Client{}
	}
	if s.state.Projects == nil {
		s.state.Projects = []*Project{}
	}
	if s.state.Assignments == nil {
		s.state.Assignments = []*Assignment{}
	}
	return s, nil
}

func (s *Store) saveLocked() error {
	b, err := json.MarshalIndent(s.state, "", "  ")
	if err != nil {
		return err
	}
	tmp := s.path + ".tmp"
	if err := os.WriteFile(tmp, b, 0o644); err != nil {
		return err
	}
	return os.Rename(tmp, s.path)
}

func (s *Store) register(req registerRequest, ip string) (*Client, error) {
	s.mu.Lock()
	defer s.mu.Unlock()

	now := time.Now()
	for _, c := range s.state.Clients {
		if req.Hostname != "" && strings.EqualFold(c.Hostname, req.Hostname) {
			c.Name = fallback(req.Name, c.Name)
			if o := strings.TrimSpace(req.Owner); o != "" {
				c.Owner = o
			}
			c.OS = req.OS
			c.Version = req.Version
			c.Screen = req.Screen
			c.LastIP = ip
			c.LastSeen = now
			if err := s.saveLocked(); err != nil {
				return nil, err
			}
			return c, nil
		}
	}

	c := &Client{
		ID:        "c_" + randomHex(5),
		Name:      fallback(req.Name, req.Hostname),
		Owner:     strings.TrimSpace(req.Owner),
		Hostname:  req.Hostname,
		OS:        req.OS,
		Version:   req.Version,
		Screen:    req.Screen,
		Token:     randomHex(24),
		LastIP:    ip,
		CreatedAt: now,
		LastSeen:  now,
	}
	s.state.Clients = append(s.state.Clients, c)
	if err := s.saveLocked(); err != nil {
		return nil, err
	}
	return c, nil
}

// heartbeat 更新客户端最后心跳时间。返回找到的客户端，以及本次心跳是否为
// “离线→在线”的状态翻转（此前 LastSeen 为零或距上次心跳超过 90 秒），供上层写日志。
func (s *Store) heartbeat(token, ip string) (*Client, bool) {
	s.mu.Lock()
	defer s.mu.Unlock()

	now := time.Now()
	for _, c := range s.state.Clients {
		if subtle.ConstantTimeCompare([]byte(c.Token), []byte(token)) == 1 {
			prev := c.LastSeen
			c.LastSeen = now
			c.LastIP = ip
			_ = s.saveLocked()
			fresh := prev.IsZero() || now.Sub(prev) > 90*time.Second
			return c, fresh
		}
	}
	return nil, false
}

func (s *Store) clientByToken(token string) (*Client, bool) {
	s.mu.Lock()
	defer s.mu.Unlock()

	for _, c := range s.state.Clients {
		if subtle.ConstantTimeCompare([]byte(c.Token), []byte(token)) == 1 {
			return c, true
		}
	}
	return nil, false
}

type clientView struct {
	ID       string    `json:"id"`
	Name     string    `json:"name"`
	Hostname string    `json:"hostname"`
	OS       string    `json:"os"`
	Version  string    `json:"version"`
	Screen   Screen    `json:"screen"`
	LastIP   string    `json:"lastIp"`
	LastSeen time.Time `json:"lastSeen"`
	Online   bool      `json:"online"`
}

func (s *Store) clients() []clientView {
	s.mu.Lock()
	defer s.mu.Unlock()

	out := make([]clientView, 0, len(s.state.Clients))
	now := time.Now()
	for _, c := range s.state.Clients {
		out = append(out, clientView{
			ID:       c.ID,
			Name:     c.Name,
			Hostname: c.Hostname,
			OS:       c.OS,
			Version:  c.Version,
			Screen:   c.Screen,
			LastIP:   c.LastIP,
			LastSeen: c.LastSeen,
			Online:   now.Sub(c.LastSeen) < 90*time.Second,
		})
	}
	return out
}

func (s *Store) projects() []Project {
	s.mu.Lock()
	defer s.mu.Unlock()

	out := make([]Project, 0, len(s.state.Projects))
	for _, p := range s.state.Projects {
		out = append(out, *p)
	}
	// 最新的项目排在最前面。
	sort.Slice(out, func(i, j int) bool {
		return out[i].UpdatedAt.After(out[j].UpdatedAt)
	})
	return out
}

func (s *Store) project(id string) (Project, bool) {
	s.mu.Lock()
	defer s.mu.Unlock()

	for _, p := range s.state.Projects {
		if p.ID == id {
			return *p, true
		}
	}
	return Project{}, false
}

// projectsFor 按可见范围返回项目：admin 为 true 时返回全部，否则只返回 owner 自己的项目。
func (s *Store) projectsFor(owner string, admin bool) []Project {
	s.mu.Lock()
	defer s.mu.Unlock()

	out := make([]Project, 0, len(s.state.Projects))
	for _, p := range s.state.Projects {
		if admin || p.Owner == owner {
			out = append(out, *p)
		}
	}
	sort.Slice(out, func(i, j int) bool {
		return out[i].UpdatedAt.After(out[j].UpdatedAt)
	})
	return out
}

// projectFor 返回可见的单个项目（web 端）：admin 或属主本人可见，否则返回不存在（避免泄露）。
func (s *Store) projectFor(id, owner string, admin bool) (Project, bool) {
	s.mu.Lock()
	defer s.mu.Unlock()

	for _, p := range s.state.Projects {
		if p.ID != id {
			continue
		}
		if admin || p.Owner == owner {
			return *p, true
		}
		return Project{}, false
	}
	return Project{}, false
}

// projectForClient 返回客户端可见的单个项目：管理员客户端、属主本人，或该客户端已被分配该项目的任务（执行时需拉取步骤）。
func (s *Store) projectForClient(id, clientID, owner string, admin bool) (Project, bool) {
	s.mu.Lock()
	defer s.mu.Unlock()

	for _, p := range s.state.Projects {
		if p.ID != id {
			continue
		}
		if admin || p.Owner == owner {
			return *p, true
		}
		for _, a := range s.state.Assignments {
			if a.ClientID == clientID && a.ProjectID == id && a.Status != "declined" {
				return *p, true
			}
		}
		return Project{}, false
	}
	return Project{}, false
}

func (s *Store) createProjectWithSteps(name, owner string, steps []map[string]any) *Project {
	s.mu.Lock()
	defer s.mu.Unlock()

	if steps == nil {
		steps = []map[string]any{}
	}
	now := time.Now()
	p := &Project{
		ID:        "p_" + randomHex(5),
		Name:      name,
		Owner:     owner,
		Steps:     steps,
		CreatedAt: now,
		UpdatedAt: now,
	}
	s.state.Projects = append(s.state.Projects, p)
	_ = s.saveLocked()
	return p
}

func (s *Store) updateProject(id, name string, steps []map[string]any) (Project, bool) {
	s.mu.Lock()
	defer s.mu.Unlock()

	for _, p := range s.state.Projects {
		if p.ID == id {
			if strings.TrimSpace(name) != "" {
				p.Name = name
			}
			if steps != nil {
				p.Steps = steps
			}
			p.UpdatedAt = time.Now()
			_ = s.saveLocked()
			return *p, true
		}
	}
	return Project{}, false
}

func (s *Store) statsFor(owner string, admin bool) map[string]any {
	s.mu.Lock()
	defer s.mu.Unlock()

	now := time.Now()
	online := 0
	for _, c := range s.state.Clients {
		if now.Sub(c.LastSeen) < 90*time.Second {
			online++
		}
	}
	projects := 0
	for _, p := range s.state.Projects {
		if admin || p.Owner == owner {
			projects++
		}
	}
	return map[string]any{
		"clientsTotal":  len(s.state.Clients),
		"clientsOnline": online,
		"projects":      projects,
		"serverTime":    now,
	}
}

// sendProject 把项目下发给选中的在线客户端，返回实际发送数量。
func (s *Store) sendProject(projectID string, clientIDs []string, loops int) (int, error) {
	s.mu.Lock()
	defer s.mu.Unlock()

	var project *Project
	for _, p := range s.state.Projects {
		if p.ID == projectID {
			project = p
			break
		}
	}
	if project == nil {
		return 0, errors.New("项目不存在")
	}

	now := time.Now()
	seen := make(map[string]bool, len(clientIDs))
	sent := 0
	for _, id := range clientIDs {
		if seen[id] {
			continue
		}
		seen[id] = true

		var client *Client
		for _, c := range s.state.Clients {
			if c.ID == id {
				client = c
				break
			}
		}
		if client == nil || now.Sub(client.LastSeen) >= 90*time.Second {
			continue
		}

		kept := make([]*Assignment, 0, len(s.state.Assignments))
		for _, a := range s.state.Assignments {
			if a.ClientID == id && a.ProjectID == projectID && a.Status == "pending" {
				continue
			}
			kept = append(kept, a)
		}
		s.state.Assignments = append(kept, &Assignment{
			ID:          "a_" + randomHex(6),
			ProjectID:   projectID,
			ProjectName: project.Name,
			ClientID:    id,
			Loops:       loops,
			Status:      "pending",
			CreatedAt:   now,
			UpdatedAt:   now,
		})
		sent++
	}

	if sent == 0 {
		return 0, errors.New("没有可发送的在线客户端")
	}
	if err := s.saveLocked(); err != nil {
		return 0, err
	}
	return sent, nil
}

func (s *Store) pendingAssignments(clientID string) []Assignment {
	s.mu.Lock()
	defer s.mu.Unlock()

	out := make([]Assignment, 0)
	for _, a := range s.state.Assignments {
		if a.ClientID == clientID && a.Status == "pending" {
			out = append(out, *a)
		}
	}
	return out
}

func (s *Store) ackAssignment(clientID, id, status string) bool {
	s.mu.Lock()
	defer s.mu.Unlock()

	for _, a := range s.state.Assignments {
		if a.ID != id || a.ClientID != clientID {
			continue
		}
		if a.Status == "pending" {
			if status != "accepted" && status != "declined" {
				return false
			}
		} else if a.Status == "accepted" {
			if status != "done" && status != "failed" && status != "canceled" {
				return false
			}
		} else {
			return false
		}
		a.Status = status
		a.UpdatedAt = time.Now()
		_ = s.saveLocked()
		return true
	}
	return false
}

// deleteProject 删除项目及其未执行的远程任务。
func (s *Store) deleteProject(id string) bool {
	s.mu.Lock()
	defer s.mu.Unlock()

	for i, p := range s.state.Projects {
		if p.ID != id {
			continue
		}
		s.state.Projects = append(s.state.Projects[:i], s.state.Projects[i+1:]...)
		kept := make([]*Assignment, 0, len(s.state.Assignments))
		for _, a := range s.state.Assignments {
			if a.ProjectID != id {
				kept = append(kept, a)
			}
		}
		s.state.Assignments = kept
		_ = s.saveLocked()
		return true
	}
	return false
}

type registerRequest struct {
	Name     string `json:"name"`
	Owner    string `json:"owner"`
	Hostname string `json:"hostname"`
	OS       string `json:"os"`
	Version  string `json:"version"`
	Screen   Screen `json:"screen"`
}

// fnosBinding 记录已关联的飞牛账号；关联后从飞牛桌面打开可直接登录。
type fnosBinding struct {
	UID     string    `json:"uid"`
	Name    string    `json:"name"`
	BoundAt time.Time `json:"boundAt"`
}

// User 是控制台登录账号。passwordHash 格式为 saltHex$hashHex（SHA-256）。
type User struct {
	Username     string    `json:"username"`
	PasswordHash string    `json:"passwordHash"`
	IsAdmin      bool      `json:"isAdmin"`
	CreatedAt    time.Time `json:"createdAt"`
}

// sessionInfo 记录一次会话对应的账号与管理员身份。
type sessionInfo struct {
	username string
	isAdmin  bool
	exp      time.Time
}

type App struct {
	store      *Store
	executions *executionStore
	logs       *logStore
	password   string
	mu         sync.Mutex
	sessions   map[string]sessionInfo
	bindPath   string
	bindings   map[string]fnosBinding
	usersPath  string
	users      map[string]*User

	presenceMu      sync.Mutex
	offlineNotified map[string]bool
}

func (a *App) sessionOf(r *http.Request) (sessionInfo, bool) {
	// 桌面客户端通过 X-Session-Token 头携带会话令牌；浏览器走 Cookie。
	token := r.Header.Get("X-Session-Token")
	if token == "" {
		if c, err := r.Cookie("litemind_session"); err == nil {
			token = c.Value
		}
	}
	if token == "" {
		return sessionInfo{}, false
	}
	a.mu.Lock()
	s, ok := a.sessions[token]
	a.mu.Unlock()
	if !ok || time.Now().After(s.exp) {
		return sessionInfo{}, false
	}
	return s, true
}

func (a *App) authed(r *http.Request) bool {
	_, ok := a.sessionOf(r)
	return ok
}

// needsSetup 返回应用是否尚未初始化（无任何用户），此时仅允许访问 /setup 完成首次管理员设置。
func (a *App) needsSetup() bool {
	a.mu.Lock()
	defer a.mu.Unlock()
	return len(a.users) == 0
}

// isAdmin 判断当前请求是否具备管理员权限：网关联动的飞牛账号或管理员会话。
func (a *App) isAdmin(r *http.Request) bool {
	if isGatewayRequest(r) {
		uid, _, _ := gatewayUser(r)
		if a.fnosBound(uid) {
			return true
		}
	}
	if s, ok := a.sessionOf(r); ok {
		return s.isAdmin
	}
	return false
}

func isGatewayRequest(r *http.Request) bool {
	v, _ := r.Context().Value(gatewayContextKey{}).(bool)
	return v
}

// fnosBound 判断飞牛账号是否已关联 LiteMind。
func (a *App) fnosBound(uid string) bool {
	if uid == "" {
		return false
	}
	a.mu.Lock()
	defer a.mu.Unlock()
	_, ok := a.bindings[uid]
	return ok
}

// bindFnos 关联飞牛账号（幂等），配置持久化到数据目录。
func (a *App) bindFnos(uid, name string) {
	if uid == "" {
		return
	}
	a.mu.Lock()
	defer a.mu.Unlock()
	if existing, ok := a.bindings[uid]; ok {
		if existing.Name == name {
			return
		}
		existing.Name = name
		a.bindings[uid] = existing
	} else {
		a.bindings[uid] = fnosBinding{UID: uid, Name: name, BoundAt: time.Now()}
	}
	b, err := json.MarshalIndent(a.bindings, "", "  ")
	if err != nil {
		return
	}
	tmp := a.bindPath + ".tmp"
	if err := os.WriteFile(tmp, b, 0o600); err != nil {
		log.Printf("保存飞牛账号关联失败: %v", err)
		return
	}
	if err := os.Rename(tmp, a.bindPath); err != nil {
		log.Printf("保存飞牛账号关联失败: %v", err)
	}
}

// hashPassword 生成 salt$hashHex 形式的密码哈希（SHA-256 + 随机盐）。
func hashPassword(password string) string {
	salt := make([]byte, 16)
	if _, err := rand.Read(salt); err != nil {
		panic(err)
	}
	h := sha256.New()
	h.Write(salt)
	h.Write([]byte(password))
	return hex.EncodeToString(salt) + "$" + hex.EncodeToString(h.Sum(nil))
}

// verifyPassword 校验明文密码是否匹配哈希。
func verifyPassword(password, hashed string) bool {
	parts := strings.SplitN(hashed, "$", 2)
	if len(parts) != 2 {
		return false
	}
	salt, err := hex.DecodeString(parts[0])
	if err != nil {
		return false
	}
	want, err := hex.DecodeString(parts[1])
	if err != nil {
		return false
	}
	h := sha256.New()
	h.Write(salt)
	h.Write([]byte(password))
	return subtle.ConstantTimeCompare(h.Sum(nil), want) == 1
}

// saveUsersLocked 持久化用户列表，调用方需持有 a.mu。
func (a *App) saveUsersLocked() {
	b, err := json.MarshalIndent(a.users, "", "  ")
	if err != nil {
		return
	}
	tmp := a.usersPath + ".tmp"
	if err := os.WriteFile(tmp, b, 0o600); err != nil {
		log.Printf("保存用户失败: %v", err)
		return
	}
	if err := os.Rename(tmp, a.usersPath); err != nil {
		log.Printf("保存用户失败: %v", err)
	}
}

// verifyAdminPassword 校验密码是否属于任一管理员账号；无用户时回退到初始管理员密码。
func (a *App) verifyAdminPassword(password string) bool {
	a.mu.Lock()
	defer a.mu.Unlock()
	for _, u := range a.users {
		if u.IsAdmin && verifyPassword(password, u.PasswordHash) {
			return true
		}
	}
	if len(a.users) == 0 {
		return subtle.ConstantTimeCompare([]byte(password), []byte(a.password)) == 1
	}
	return false
}

// currentUsername 返回当前会话用户名（未登录返回空）。
func (a *App) currentUsername(r *http.Request) string {
	if s, ok := a.sessionOf(r); ok {
		return s.username
	}
	if isGatewayRequest(r) {
		uid, name, _ := gatewayUser(r)
		if name != "" {
			return name
		}
		return uid
	}
	return ""
}

// userIsAdmin 判断指定用户名是否为管理员账号（用于客户端按属主鉴权）。
func (a *App) userIsAdmin(username string) bool {
	if username == "" {
		return false
	}
	a.mu.Lock()
	defer a.mu.Unlock()
	u, ok := a.users[username]
	return ok && u.IsAdmin
}

// gatewayUser 读取飞牛统一网关转发且已通过 NAS 登录态校验的用户信息。
func gatewayUser(r *http.Request) (uid, name string, isAdmin bool) {
	uid = strings.TrimSpace(r.Header.Get("X-Trim-Userid"))
	name = strings.TrimSpace(r.Header.Get("X-Trim-Username"))
	isAdmin = strings.EqualFold(strings.TrimSpace(r.Header.Get("X-Trim-Isadmin")), "true")
	return uid, name, isAdmin
}

func (a *App) authPage(next http.HandlerFunc) http.HandlerFunc {
	return func(w http.ResponseWriter, r *http.Request) {
		if a.needsSetup() {
			loc := "/setup"
			if isGatewayRequest(r) {
				loc = gatewayPrefix + "/setup"
			}
			http.Redirect(w, r, loc, http.StatusFound)
			return
		}
		if isGatewayRequest(r) {
			// 飞牛桌面入口：已关联的飞牛账号直接进入，其余跳转到登录页完成首次关联。
			uid, _, _ := gatewayUser(r)
			if a.fnosBound(uid) || a.authed(r) {
				next(w, r)
				return
			}
			http.Redirect(w, r, gatewayPrefix+"/login", http.StatusFound)
			return
		}
		if !a.authed(r) {
			http.Redirect(w, r, "/login", http.StatusFound)
			return
		}
		next(w, r)
	}
}

func (a *App) authAPI(next http.HandlerFunc) http.HandlerFunc {
	return func(w http.ResponseWriter, r *http.Request) {
		if a.needsSetup() {
			writeJSON(w, http.StatusUnauthorized, map[string]any{"error": "请先完成管理员初始化", "setup": true})
			return
		}
		if isGatewayRequest(r) {
			uid, _, _ := gatewayUser(r)
			if a.fnosBound(uid) || a.authed(r) {
				next(w, r)
				return
			}
			writeJSON(w, http.StatusUnauthorized, map[string]any{"error": "unauthorized"})
			return
		}
		if !a.authed(r) {
			writeJSON(w, http.StatusUnauthorized, map[string]any{"error": "unauthorized"})
			return
		}
		next(w, r)
	}
}

func (a *App) authClient(next http.HandlerFunc) http.HandlerFunc {
	return func(w http.ResponseWriter, r *http.Request) {
		token := r.Header.Get("X-Client-Token")
		if token == "" {
			writeJSON(w, http.StatusUnauthorized, map[string]any{"error": "缺少 X-Client-Token"})
			return
		}
		if _, ok := a.store.clientByToken(token); !ok {
			writeJSON(w, http.StatusUnauthorized, map[string]any{"error": "token 无效"})
			return
		}
		next(w, r)
	}
}

// authAdmin 要求请求具备管理员权限（管理端会话为管理员，或飞牛桌面已关联账号）。
func (a *App) authAdmin(next http.HandlerFunc) http.HandlerFunc {
	return func(w http.ResponseWriter, r *http.Request) {
		if !a.isAdmin(r) {
			writeJSON(w, http.StatusForbidden, map[string]any{"error": "需要管理员权限"})
			return
		}
		next(w, r)
	}
}

func (a *App) handleHealth(w http.ResponseWriter, r *http.Request) {
	writeJSON(w, http.StatusOK, map[string]any{
		"ok":        true,
		"app":       "litemind",
		"product":   "弱机智能 LiteMind",
		"version":   appVersion,
		"author":    appAuthor,
		"license":   appLicense,
		"copyright": appCopyright,
		"time":      time.Now(),
	})
}

func (a *App) handleIcon(w http.ResponseWriter, r *http.Request) {
	w.Header().Set("Content-Type", "image/png")
	w.Header().Set("Cache-Control", "public, max-age=86400")
	_, _ = w.Write(iconPNG)
}

// handleSetupPage 返回首次初始化页面；仅在未初始化（无用户）时可访问。
func (a *App) handleSetupPage(w http.ResponseWriter, r *http.Request) {
	if !a.needsSetup() {
		loc := "/login"
		if isGatewayRequest(r) {
			loc = gatewayPrefix + "/login"
		}
		http.Redirect(w, r, loc, http.StatusFound)
		return
	}
	w.Header().Set("Content-Type", "text/html; charset=utf-8")
	_, _ = w.Write(setupHTML)
}

// handleSetup 完成首次管理员初始化：创建第一个管理员账号，仅允许在未初始化状态下调用一次。
func (a *App) handleSetup(w http.ResponseWriter, r *http.Request) {
	if !a.needsSetup() {
		writeJSON(w, http.StatusForbidden, map[string]any{"error": "已完成初始化，无需重复设置"})
		return
	}
	var req struct {
		Username string `json:"username"`
		Password string `json:"password"`
	}
	if err := json.NewDecoder(r.Body).Decode(&req); err != nil {
		writeJSON(w, http.StatusBadRequest, map[string]any{"error": "请求格式不正确"})
		return
	}
	username := strings.TrimSpace(req.Username)
	if username == "" {
		writeJSON(w, http.StatusBadRequest, map[string]any{"error": "请输入用户名"})
		return
	}
	if len(req.Password) < 6 {
		writeJSON(w, http.StatusBadRequest, map[string]any{"error": "密码至少 6 位"})
		return
	}

	a.mu.Lock()
	// 双重检查：持锁后确认仍未初始化，避免并发重复创建。
	if len(a.users) != 0 {
		a.mu.Unlock()
		writeJSON(w, http.StatusForbidden, map[string]any{"error": "已完成初始化，无需重复设置"})
		return
	}
	a.users[username] = &User{
		Username:     username,
		PasswordHash: hashPassword(req.Password),
		IsAdmin:      true,
		CreatedAt:    time.Now(),
	}
	a.password = req.Password
	a.saveUsersLocked()
	token := randomHex(32)
	a.sessions[token] = sessionInfo{username: username, isAdmin: true, exp: time.Now().Add(7 * 24 * time.Hour)}
	a.mu.Unlock()

	http.SetCookie(w, &http.Cookie{
		Name:     "litemind_session",
		Value:    token,
		Path:     "/",
		HttpOnly: true,
		SameSite: http.SameSiteLaxMode,
		MaxAge:   7 * 24 * 3600,
	})
	writeJSON(w, http.StatusOK, map[string]any{"ok": true, "username": username, "isAdmin": true})
}

func (a *App) handleLoginPage(w http.ResponseWriter, r *http.Request) {
	if a.needsSetup() {
		loc := "/setup"
		if isGatewayRequest(r) {
			loc = gatewayPrefix + "/setup"
		}
		http.Redirect(w, r, loc, http.StatusFound)
		return
	}
	hint := ""
	if isGatewayRequest(r) {
		uid, name, _ := gatewayUser(r)
		if a.fnosBound(uid) || a.authed(r) {
			http.Redirect(w, r, gatewayPrefix+"/", http.StatusFound)
			return
		}
		if uid != "" {
			if name == "" {
				name = "当前飞牛账号"
			}
			hint = fmt.Sprintf(`<p class="hint">登录成功后将自动关联飞牛账号「%s」。以后从飞牛桌面打开 LiteMind 可直接进入，无需再输密码。</p>`, html.EscapeString(name))
		}
	} else if a.authed(r) {
		http.Redirect(w, r, "/", http.StatusFound)
		return
	}
	w.Header().Set("Content-Type", "text/html; charset=utf-8")
	page := string(loginHTML)
	if hint != "" {
		page = strings.Replace(page, "<!--LM_LOGIN_HINT-->", hint, 1)
	}
	_, _ = w.Write([]byte(page))
}

func (a *App) handleLogin(w http.ResponseWriter, r *http.Request) {
	if a.needsSetup() {
		writeJSON(w, http.StatusForbidden, map[string]any{"error": "请先完成管理员初始化", "setup": true})
		return
	}
	var req struct {
		Username string `json:"username"`
		Password string `json:"password"`
	}
	if err := json.NewDecoder(r.Body).Decode(&req); err != nil {
		writeJSON(w, http.StatusBadRequest, map[string]any{"error": "请求格式不正确"})
		return
	}
	username := strings.TrimSpace(req.Username)
	isAdmin := false
	if username == "" {
		// 兼容旧版仅密码登录：校验初始管理员密码，授予管理员权限。
		if subtle.ConstantTimeCompare([]byte(req.Password), []byte(a.password)) != 1 {
			writeJSON(w, http.StatusUnauthorized, map[string]any{"error": "密码不正确"})
			return
		}
		username = "admin"
		isAdmin = true
	} else {
		a.mu.Lock()
		u, ok := a.users[username]
		a.mu.Unlock()
		if !ok || !verifyPassword(req.Password, u.PasswordHash) {
			writeJSON(w, http.StatusUnauthorized, map[string]any{"error": "用户名或密码不正确"})
			return
		}
		isAdmin = u.IsAdmin
	}

	token := randomHex(32)
	a.mu.Lock()
	for k, s := range a.sessions {
		if time.Now().After(s.exp) {
			delete(a.sessions, k)
		}
	}
	a.sessions[token] = sessionInfo{username: username, isAdmin: isAdmin, exp: time.Now().Add(7 * 24 * time.Hour)}
	a.mu.Unlock()

	http.SetCookie(w, &http.Cookie{
		Name:     "litemind_session",
		Value:    token,
		Path:     "/",
		HttpOnly: true,
		SameSite: http.SameSiteLaxMode,
		MaxAge:   7 * 24 * 3600,
	})
	if isGatewayRequest(r) {
		// 从飞牛桌面首次登录成功后，自动关联当前飞牛账号，之后免密进入。
		uid, name, _ := gatewayUser(r)
		if uid != "" {
			a.bindFnos(uid, name)
			log.Printf("已关联飞牛账号: %s (%s)", name, uid)
		}
	}
	writeJSON(w, http.StatusOK, map[string]any{"ok": true, "username": username, "isAdmin": isAdmin, "token": token})
}

func (a *App) handleLogout(w http.ResponseWriter, r *http.Request) {
	if c, err := r.Cookie("litemind_session"); err == nil {
		a.mu.Lock()
		delete(a.sessions, c.Value)
		a.mu.Unlock()
	}
	http.SetCookie(w, &http.Cookie{
		Name:     "litemind_session",
		Value:    "",
		Path:     "/",
		HttpOnly: true,
		MaxAge:   -1,
	})
	writeJSON(w, http.StatusOK, map[string]any{"ok": true})
}

func (a *App) handleIndex(w http.ResponseWriter, r *http.Request) {
	w.Header().Set("Content-Type", "text/html; charset=utf-8")
	html := string(indexHTML)
	if isGatewayRequest(r) {
		_, name, _ := gatewayUser(r)
		payload, _ := json.Marshal(map[string]any{
			"user":    name,
			"isAdmin": true,
		})
		boot := "<script>window.__LM_GATEWAY=" + string(payload) + ";</script>"
		html = strings.Replace(html, "<!--LM_GATEWAY_BOOT-->", boot, 1)
	}
	_, _ = w.Write([]byte(html))
}

func (a *App) handleEditor(w http.ResponseWriter, r *http.Request) {
	w.Header().Set("Content-Type", "text/html; charset=utf-8")
	_, _ = w.Write(editorHTML)
}

func (a *App) handleRegister(w http.ResponseWriter, r *http.Request) {
	var req registerRequest
	if err := json.NewDecoder(r.Body).Decode(&req); err != nil {
		writeJSON(w, http.StatusBadRequest, map[string]any{"error": "请求格式不正确"})
		return
	}
	// 注册接口由 authAPI 保护，必须已登录；将客户端属主绑定为当前登录用户，防止客户端伪造 Owner。
	if u := a.currentUsername(r); u != "" {
		req.Owner = u
	}
	if strings.TrimSpace(req.Hostname) == "" && strings.TrimSpace(req.Name) == "" {
		writeJSON(w, http.StatusBadRequest, map[string]any{"error": "hostname 或 name 至少填一个"})
		return
	}
	c, err := a.store.register(req, clientIP(r))
	if err != nil {
		writeJSON(w, http.StatusInternalServerError, map[string]any{"error": err.Error()})
		return
	}
	a.onClientOnline(c)
	writeJSON(w, http.StatusOK, map[string]any{
		"clientId": c.ID,
		"token":    c.Token,
		"name":     c.Name,
	})
}

func (a *App) handleHeartbeat(w http.ResponseWriter, r *http.Request) {
	token := r.Header.Get("X-Client-Token")
	if token == "" {
		writeJSON(w, http.StatusUnauthorized, map[string]any{"error": "缺少 X-Client-Token"})
		return
	}
	c, fresh := a.store.heartbeat(token, clientIP(r))
	if c == nil {
		writeJSON(w, http.StatusUnauthorized, map[string]any{"error": "token 无效"})
		return
	}
	if fresh {
		a.onClientOnline(c)
	}
	writeJSON(w, http.StatusOK, map[string]any{"ok": true, "time": time.Now()})
}

func (a *App) handleClients(w http.ResponseWriter, r *http.Request) {
	writeJSON(w, http.StatusOK, map[string]any{"clients": a.store.clients()})
}

// clientActor 从客户端 token 解析出 clientID、属主与是否管理员客户端。
func (a *App) clientActor(r *http.Request) (clientID, owner string, admin bool, ok bool) {
	c, ok := a.store.clientByToken(r.Header.Get("X-Client-Token"))
	if !ok {
		return "", "", false, false
	}
	owner = c.Owner
	return c.ID, owner, a.userIsAdmin(owner), true
}

func (a *App) handleClientListProjects(w http.ResponseWriter, r *http.Request) {
	_, owner, admin, ok := a.clientActor(r)
	if !ok {
		writeJSON(w, http.StatusUnauthorized, map[string]any{"error": "token 无效"})
		return
	}
	writeJSON(w, http.StatusOK, map[string]any{"projects": a.store.projectsFor(owner, admin)})
}

func (a *App) handleClientGetProject(w http.ResponseWriter, r *http.Request) {
	clientID, owner, admin, ok := a.clientActor(r)
	if !ok {
		writeJSON(w, http.StatusUnauthorized, map[string]any{"error": "token 无效"})
		return
	}
	p, ok := a.store.projectForClient(r.PathValue("id"), clientID, owner, admin)
	if !ok {
		writeJSON(w, http.StatusNotFound, map[string]any{"error": "项目不存在"})
		return
	}
	writeJSON(w, http.StatusOK, p)
}

func (a *App) handleClientCreateProject(w http.ResponseWriter, r *http.Request) {
	_, owner, _, ok := a.clientActor(r)
	if !ok {
		writeJSON(w, http.StatusUnauthorized, map[string]any{"error": "token 无效"})
		return
	}
	var req struct {
		Name  string           `json:"name"`
		Steps []map[string]any `json:"steps"`
	}
	if err := json.NewDecoder(r.Body).Decode(&req); err != nil {
		writeJSON(w, http.StatusBadRequest, map[string]any{"error": "请求格式不正确"})
		return
	}
	name := strings.TrimSpace(req.Name)
	if name == "" {
		writeJSON(w, http.StatusBadRequest, map[string]any{"error": "项目名称不能为空"})
		return
	}
	writeJSON(w, http.StatusCreated, a.store.createProjectWithSteps(name, owner, req.Steps))
}

func (a *App) handleSendProject(w http.ResponseWriter, r *http.Request) {
	// 只能发送自己可见的项目（管理员可发全部）。
	p, ok := a.store.projectFor(r.PathValue("id"), a.currentUsername(r), a.isAdmin(r))
	if !ok {
		writeJSON(w, http.StatusNotFound, map[string]any{"error": "项目不存在"})
		return
	}
	var req struct {
		ClientIDs []string `json:"clientIds"`
		Loops     int      `json:"loops"`
	}
	if err := json.NewDecoder(r.Body).Decode(&req); err != nil {
		writeJSON(w, http.StatusBadRequest, map[string]any{"error": "请求格式不正确"})
		return
	}
	if len(req.ClientIDs) == 0 {
		writeJSON(w, http.StatusBadRequest, map[string]any{"error": "请选择至少一个在线客户端"})
		return
	}
	loops := req.Loops
	if loops < 1 {
		loops = 1
	}
	if loops > 999 {
		loops = 999
	}
	sent, err := a.store.sendProject(r.PathValue("id"), req.ClientIDs, loops)
	if err != nil {
		writeJSON(w, http.StatusBadRequest, map[string]any{"error": err.Error()})
		return
	}
	a.logSystem("info", fmt.Sprintf("向 %d 个客户端派发任务：%s（循环 %d 次）", sent, p.Name, loops))
	writeJSON(w, http.StatusOK, map[string]any{"sent": sent})
}

func (a *App) handleClientAssignments(w http.ResponseWriter, r *http.Request) {
	client, ok := a.store.clientByToken(r.Header.Get("X-Client-Token"))
	if !ok {
		writeJSON(w, http.StatusUnauthorized, map[string]any{"error": "token 无效"})
		return
	}
	writeJSON(w, http.StatusOK, map[string]any{"assignments": a.store.pendingAssignments(client.ID)})
}

func (a *App) handleClientAckAssignment(w http.ResponseWriter, r *http.Request) {
	var req struct {
		Status string `json:"status"`
	}
	if err := json.NewDecoder(r.Body).Decode(&req); err != nil {
		writeJSON(w, http.StatusBadRequest, map[string]any{"error": "请求格式不正确"})
		return
	}
	status := strings.ToLower(strings.TrimSpace(req.Status))
	if status != "accepted" && status != "declined" && status != "done" && status != "failed" && status != "canceled" {
		writeJSON(w, http.StatusBadRequest, map[string]any{"error": "status 只能为 accepted/declined/done/failed/canceled"})
		return
	}
	client, ok := a.store.clientByToken(r.Header.Get("X-Client-Token"))
	if !ok {
		writeJSON(w, http.StatusUnauthorized, map[string]any{"error": "token 无效"})
		return
	}
	if !a.store.ackAssignment(client.ID, r.PathValue("id"), status) {
		writeJSON(w, http.StatusNotFound, map[string]any{"error": "任务不存在或状态不允许"})
		return
	}
	writeJSON(w, http.StatusOK, map[string]any{"ok": true})
}

func (a *App) handleClientUpdateProject(w http.ResponseWriter, r *http.Request) {
	clientID, owner, admin, ok := a.clientActor(r)
	if !ok {
		writeJSON(w, http.StatusUnauthorized, map[string]any{"error": "token 无效"})
		return
	}
	var req struct {
		Name  string           `json:"name"`
		Steps []map[string]any `json:"steps"`
	}
	if err := json.NewDecoder(r.Body).Decode(&req); err != nil {
		writeJSON(w, http.StatusBadRequest, map[string]any{"error": "请求格式不正确"})
		return
	}
	if _, ok := a.store.projectForClient(r.PathValue("id"), clientID, owner, admin); !ok {
		writeJSON(w, http.StatusNotFound, map[string]any{"error": "项目不存在"})
		return
	}
	p, ok := a.store.updateProject(r.PathValue("id"), strings.TrimSpace(req.Name), req.Steps)
	if !ok {
		writeJSON(w, http.StatusNotFound, map[string]any{"error": "项目不存在"})
		return
	}
	writeJSON(w, http.StatusOK, p)
}

func (a *App) handleClientDeleteProject(w http.ResponseWriter, r *http.Request) {
	clientID, owner, admin, ok := a.clientActor(r)
	if !ok {
		writeJSON(w, http.StatusUnauthorized, map[string]any{"error": "token 无效"})
		return
	}
	if _, ok := a.store.projectForClient(r.PathValue("id"), clientID, owner, admin); !ok {
		writeJSON(w, http.StatusNotFound, map[string]any{"error": "项目不存在"})
		return
	}
	// 删除项目属高危操作，必须验证管理员登录密码。
	var req struct {
		Password string `json:"password"`
	}
	_ = json.NewDecoder(r.Body).Decode(&req)
	if !a.verifyAdminPassword(req.Password) {
		writeJSON(w, http.StatusForbidden, map[string]any{"error": "密码不正确，无法删除项目"})
		return
	}
	if !a.store.deleteProject(r.PathValue("id")) {
		writeJSON(w, http.StatusNotFound, map[string]any{"error": "项目不存在"})
		return
	}
	writeJSON(w, http.StatusOK, map[string]any{"ok": true})
}

func (a *App) handleStats(w http.ResponseWriter, r *http.Request) {
	writeJSON(w, http.StatusOK, a.store.statsFor(a.currentUsername(r), a.isAdmin(r)))
}

func (a *App) handleListProjects(w http.ResponseWriter, r *http.Request) {
	owner := a.currentUsername(r)
	admin := a.isAdmin(r)
	writeJSON(w, http.StatusOK, map[string]any{"projects": a.store.projectsFor(owner, admin)})
}

func (a *App) handleCreateProject(w http.ResponseWriter, r *http.Request) {
	var req struct {
		Name string `json:"name"`
	}
	if err := json.NewDecoder(r.Body).Decode(&req); err != nil {
		writeJSON(w, http.StatusBadRequest, map[string]any{"error": "请求格式不正确"})
		return
	}
	name := strings.TrimSpace(req.Name)
	if name == "" {
		writeJSON(w, http.StatusBadRequest, map[string]any{"error": "项目名称不能为空"})
		return
	}
	writeJSON(w, http.StatusCreated, a.store.createProjectWithSteps(name, a.currentUsername(r), nil))
}

func (a *App) handleGetProject(w http.ResponseWriter, r *http.Request) {
	p, ok := a.store.projectFor(r.PathValue("id"), a.currentUsername(r), a.isAdmin(r))
	if !ok {
		writeJSON(w, http.StatusNotFound, map[string]any{"error": "项目不存在"})
		return
	}
	writeJSON(w, http.StatusOK, p)
}

func (a *App) handleUpdateProject(w http.ResponseWriter, r *http.Request) {
	var req struct {
		Name  string           `json:"name"`
		Steps []map[string]any `json:"steps"`
	}
	if err := json.NewDecoder(r.Body).Decode(&req); err != nil {
		writeJSON(w, http.StatusBadRequest, map[string]any{"error": "请求格式不正确"})
		return
	}
	if _, ok := a.store.projectFor(r.PathValue("id"), a.currentUsername(r), a.isAdmin(r)); !ok {
		writeJSON(w, http.StatusNotFound, map[string]any{"error": "项目不存在"})
		return
	}
	p, ok := a.store.updateProject(r.PathValue("id"), strings.TrimSpace(req.Name), req.Steps)
	if !ok {
		writeJSON(w, http.StatusNotFound, map[string]any{"error": "项目不存在"})
		return
	}
	writeJSON(w, http.StatusOK, p)
}

func writeJSON(w http.ResponseWriter, status int, v any) {
	w.Header().Set("Content-Type", "application/json; charset=utf-8")
	w.Header().Set("Cache-Control", "no-store")
	w.WriteHeader(status)
	_ = json.NewEncoder(w).Encode(v)
}

func withLogging(next http.Handler) http.Handler {
	return http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		start := time.Now()
		next.ServeHTTP(w, r)
		log.Printf("%s %s %s", r.Method, r.URL.Path, time.Since(start).Round(time.Millisecond))
	})
}

func clientIP(r *http.Request) string {
	host, _, err := net.SplitHostPort(r.RemoteAddr)
	if err == nil {
		return host
	}
	return r.RemoteAddr
}

func (a *App) handleMe(w http.ResponseWriter, r *http.Request) {
	resp := map[string]any{
		"username": a.currentUsername(r),
		"isAdmin":  a.isAdmin(r),
	}
	if isGatewayRequest(r) {
		uid, name, isFnosAdmin := gatewayUser(r)
		resp["gateway"] = true
		resp["loginMethod"] = "fnos"
		resp["fnosUid"] = uid
		resp["fnosName"] = name
		resp["fnosIsAdmin"] = isFnosAdmin
		resp["fnosBound"] = a.fnosBound(uid)
	} else {
		resp["gateway"] = false
		resp["loginMethod"] = "password"
	}
	writeJSON(w, http.StatusOK, resp)
}

func (a *App) handleListUsers(w http.ResponseWriter, r *http.Request) {
	a.mu.Lock()
	defer a.mu.Unlock()
	users := make([]map[string]any, 0, len(a.users))
	for _, u := range a.users {
		users = append(users, map[string]any{
			"username":  u.Username,
			"isAdmin":   u.IsAdmin,
			"createdAt": u.CreatedAt,
		})
	}
	sort.Slice(users, func(i, j int) bool {
		return users[i]["username"].(string) < users[j]["username"].(string)
	})
	writeJSON(w, http.StatusOK, map[string]any{"users": users})
}

func (a *App) handleCreateUser(w http.ResponseWriter, r *http.Request) {
	operator := a.currentUsername(r)
	var req struct {
		Username string `json:"username"`
		Password string `json:"password"`
		IsAdmin  bool   `json:"isAdmin"`
	}
	if err := json.NewDecoder(r.Body).Decode(&req); err != nil {
		writeJSON(w, http.StatusBadRequest, map[string]any{"error": "请求格式不正确"})
		return
	}
	username := strings.TrimSpace(req.Username)
	if username == "" {
		writeJSON(w, http.StatusBadRequest, map[string]any{"error": "用户名不能为空"})
		return
	}
	if len(req.Password) < 6 {
		writeJSON(w, http.StatusBadRequest, map[string]any{"error": "密码至少 6 位"})
		return
	}
	a.mu.Lock()
	defer a.mu.Unlock()
	if _, exists := a.users[username]; exists {
		writeJSON(w, http.StatusConflict, map[string]any{"error": "用户名已存在"})
		return
	}
	a.users[username] = &User{
		Username:     username,
		PasswordHash: hashPassword(req.Password),
		IsAdmin:      req.IsAdmin,
		CreatedAt:    time.Now(),
	}
	a.saveUsersLocked()
	log.Printf("用户管理：新增用户 %s（管理员=%v），操作人 %s", username, req.IsAdmin, operator)
	writeJSON(w, http.StatusOK, map[string]any{"ok": true})
}

func (a *App) handleDeleteUser(w http.ResponseWriter, r *http.Request) {
	username := r.PathValue("username")
	operator := a.currentUsername(r)
	if username == "" {
		writeJSON(w, http.StatusBadRequest, map[string]any{"error": "缺少用户名"})
		return
	}
	a.mu.Lock()
	defer a.mu.Unlock()
	u, ok := a.users[username]
	if !ok {
		writeJSON(w, http.StatusNotFound, map[string]any{"error": "用户不存在"})
		return
	}
	if username == operator {
		writeJSON(w, http.StatusForbidden, map[string]any{"error": "不能删除当前登录的账号"})
		return
	}
	if u.IsAdmin {
		admins := 0
		for _, x := range a.users {
			if x.IsAdmin {
				admins++
			}
		}
		if admins <= 1 {
			writeJSON(w, http.StatusForbidden, map[string]any{"error": "不能删除最后一个管理员账号"})
			return
		}
	}
	delete(a.users, username)
	a.saveUsersLocked()
	log.Printf("用户管理：删除用户 %s，操作人 %s", username, operator)
	writeJSON(w, http.StatusOK, map[string]any{"ok": true})
}

func (a *App) handleResetPassword(w http.ResponseWriter, r *http.Request) {
	username := r.PathValue("username")
	operator := a.currentUsername(r)
	var req struct {
		Password string `json:"password"`
	}
	if err := json.NewDecoder(r.Body).Decode(&req); err != nil {
		writeJSON(w, http.StatusBadRequest, map[string]any{"error": "请求格式不正确"})
		return
	}
	if len(req.Password) < 6 {
		writeJSON(w, http.StatusBadRequest, map[string]any{"error": "密码至少 6 位"})
		return
	}
	a.mu.Lock()
	defer a.mu.Unlock()
	u, ok := a.users[username]
	if !ok {
		writeJSON(w, http.StatusNotFound, map[string]any{"error": "用户不存在"})
		return
	}
	u.PasswordHash = hashPassword(req.Password)
	a.saveUsersLocked()
	log.Printf("用户管理：重置用户 %s 的密码，操作人 %s", username, operator)
	writeJSON(w, http.StatusOK, map[string]any{"ok": true})
}

func (a *App) handleListFnosBindings(w http.ResponseWriter, r *http.Request) {
	a.mu.Lock()
	defer a.mu.Unlock()
	list := make([]map[string]any, 0, len(a.bindings))
	for _, b := range a.bindings {
		list = append(list, map[string]any{
			"uid":     b.UID,
			"name":    b.Name,
			"boundAt": b.BoundAt,
		})
	}
	sort.Slice(list, func(i, j int) bool {
		return list[i]["boundAt"].(time.Time).Before(list[j]["boundAt"].(time.Time))
	})
	writeJSON(w, http.StatusOK, map[string]any{"bindings": list})
}

func (a *App) handleUnbindFnos(w http.ResponseWriter, r *http.Request) {
	uid := r.PathValue("uid")
	operator := a.currentUsername(r)
	if uid == "" {
		writeJSON(w, http.StatusBadRequest, map[string]any{"error": "缺少 uid"})
		return
	}
	a.mu.Lock()
	defer a.mu.Unlock()
	if _, ok := a.bindings[uid]; !ok {
		writeJSON(w, http.StatusNotFound, map[string]any{"error": "关联不存在"})
		return
	}
	delete(a.bindings, uid)
	b, _ := json.MarshalIndent(a.bindings, "", "  ")
	tmp := a.bindPath + ".tmp"
	_ = os.WriteFile(tmp, b, 0o600)
	_ = os.Rename(tmp, a.bindPath)
	log.Printf("用户管理：解除飞牛账号关联 %s，操作人 %s", uid, operator)
	writeJSON(w, http.StatusOK, map[string]any{"ok": true})
}

func randomHex(n int) string {
	b := make([]byte, n)
	if _, err := rand.Read(b); err != nil {
		panic(err)
	}
	return hex.EncodeToString(b)
}

func fallback(v, d string) string {
	if strings.TrimSpace(v) != "" {
		return v
	}
	return d
}

func firstNonEmpty(values ...string) string {
	for _, v := range values {
		if strings.TrimSpace(v) != "" {
			return v
		}
	}
	return ""
}

// stripBOM 去除字符串开头的 UTF-8 BOM，避免记事本等工具保存配置文件时混入不可见字符。
func stripBOM(s string) string {
	return strings.TrimPrefix(s, "\ufeff")
}

func loadPassword(confDir, dataDir string) (string, string) {
	if p := stripBOM(os.Getenv("LITEMIND_ADMIN_PASSWORD")); p != "" {
		return p, "环境变量 LITEMIND_ADMIN_PASSWORD"
	}
	dir := confDir
	if strings.TrimSpace(dir) == "" {
		dir = dataDir
	}
	path := filepath.Join(dir, "admin.password")
	if b, err := os.ReadFile(path); err == nil {
		if p := strings.TrimSpace(stripBOM(string(b))); p != "" {
			return p, path
		}
	}
	// 未设置初始密码：返回空，交由网页首次设置流程（/setup）处理，
	// 不再随机生成难以找到的密码写入文件。
	return "", ""
}

// loadUsers 加载用户列表；首次启动且已设置初始管理员密码时种子一个管理员账号，
// 未设置密码时返回空用户表（进入未初始化状态，由网页 /setup 完成首次设置）。
func loadUsers(dataDir, adminPassword, adminUsername string) (map[string]*User, string) {
	path := filepath.Join(dataDir, "users.json")
	users := make(map[string]*User)
	if b, err := os.ReadFile(path); err == nil {
		if err := json.Unmarshal(b, &users); err == nil && len(users) > 0 {
			return users, path
		}
	}
	if strings.TrimSpace(adminPassword) == "" {
		// 未设置初始密码：保持未初始化，等待网页首次设置创建第一个管理员。
		return users, path
	}
	if strings.TrimSpace(adminUsername) == "" {
		adminUsername = "admin"
	}
	users[adminUsername] = &User{
		Username:     adminUsername,
		PasswordHash: hashPassword(adminPassword),
		IsAdmin:      true,
		CreatedAt:    time.Now(),
	}
	b, _ := json.MarshalIndent(users, "", "  ")
	_ = os.MkdirAll(dataDir, 0o755)
	tmp := path + ".tmp"
	_ = os.WriteFile(tmp, b, 0o600)
	_ = os.Rename(tmp, path)
	return users, path
}

func (a *App) logSystem(level, message string) {
	if a.logs == nil {
		return
	}
	a.logs.Append(level, "system", "系统", message, "", "")
}

func (a *App) logClientEvent(level string, c *Client, message string) {
	if a.logs == nil || c == nil {
		return
	}
	a.logs.Append(level, "client", c.Name, message, c.ID, c.Name)
}

// onClientOnline 记录客户端上线（注册或心跳恢复），并清除其离线标记。
func (a *App) onClientOnline(c *Client) {
	if c == nil {
		return
	}
	a.logClientEvent("info", c, fmt.Sprintf("客户端上线（IP %s，版本 %s）", c.LastIP, fallback(c.Version, "-")))
	a.presenceMu.Lock()
	delete(a.offlineNotified, c.ID)
	a.presenceMu.Unlock()
}

// runPresenceSweeper 定期检测长时间无心跳的客户端并记录离线日志。
func (a *App) runPresenceSweeper() {
	ticker := time.NewTicker(60 * time.Second)
	defer ticker.Stop()
	for range ticker.C {
		a.checkOfflineClients()
	}
}

func (a *App) checkOfflineClients() {
	now := time.Now()
	for _, c := range a.store.clients() {
		if now.Sub(c.LastSeen) <= 120*time.Second {
			continue
		}
		a.presenceMu.Lock()
		already := a.offlineNotified[c.ID]
		if !already {
			a.offlineNotified[c.ID] = true
		}
		a.presenceMu.Unlock()
		if !already {
			a.logClientEvent("warn", &Client{ID: c.ID, Name: c.Name, LastIP: c.LastIP}, "客户端离线（超过 120 秒无心跳）")
		}
	}
}

func main() {
	log.SetFlags(log.LstdFlags | log.Lmsgprefix)
	log.SetPrefix("[litemind] ")

	dataDir := firstNonEmpty(os.Getenv("TRIM_PKGVAR"), os.Getenv("LITEMIND_DATA"), "./data")
	confDir := os.Getenv("TRIM_PKGETC")
	port := firstNonEmpty(os.Getenv("TRIM_SERVICE_PORT"), os.Getenv("LITEMIND_PORT"), "7801")

	store, err := newStore(dataDir)
	if err != nil {
		log.Fatalf("初始化数据目录失败: %v", err)
	}
	executions, err := newExecutionStore(dataDir)
	if err != nil {
		log.Fatalf("初始化执行记录失败: %v", err)
	}
	logs, err := newLogStore(dataDir)
	if err != nil {
		log.Fatalf("初始化日志中心失败: %v", err)
	}
	password, passPath := loadPassword(confDir, dataDir)

	// 初始管理员用户名：优先环境变量，其次配置目录下的 admin.username 文件（fpk 安装向导写入）。
	adminUsername := strings.TrimSpace(stripBOM(os.Getenv("LITEMIND_ADMIN_USERNAME")))
	if adminUsername == "" {
		dir := confDir
		if strings.TrimSpace(dir) == "" {
			dir = dataDir
		}
		if b, err := os.ReadFile(filepath.Join(dir, "admin.username")); err == nil {
			adminUsername = strings.TrimSpace(stripBOM(string(b)))
		}
	}

	log.Printf("LiteMind %s · 开发者 %s · 分发协议 %s", appVersion, appAuthor, appLicense)
	log.Printf("数据目录: %s", dataDir)
	log.Printf("监听端口: %s", port)
	if passPath != "" {
		log.Printf("管理员密码来源: %s", passPath)
	}

	users, usersPath := loadUsers(dataDir, password, adminUsername)
	app := &App{
		store:           store,
		executions:      executions,
		logs:            logs,
		password:        password,
		sessions:        make(map[string]sessionInfo),
		bindPath:        filepath.Join(dataDir, "fnos-bindings.json"),
		bindings:        make(map[string]fnosBinding),
		usersPath:       usersPath,
		users:           users,
		offlineNotified: make(map[string]bool),
	}
	go executions.runRetentionCleaner()
	go executions.runStaleSweeper(func() map[string]bool {
		return app.store.offlineClientIDs(time.Now())
	})
	go logs.runRetentionCleaner()
	go app.runPresenceSweeper()
	logs.Append("info", "system", "系统", fmt.Sprintf("服务端启动 v%s（数据目录 %s）", appVersion, dataDir), "", "")
	if b, err := os.ReadFile(app.bindPath); err == nil {
		if err := json.Unmarshal(b, &app.bindings); err != nil {
			log.Printf("解析飞牛账号关联失败: %v", err)
			app.bindings = make(map[string]fnosBinding)
		} else {
			log.Printf("已加载 %d 个飞牛账号关联", len(app.bindings))
		}
	}
	log.Printf("已加载 %d 个用户", len(app.users))
	if len(app.users) == 0 {
		log.Printf("未检测到管理员账号：请打开网页完成首次设置（/setup）")
	}

	mux := http.NewServeMux()
	mux.HandleFunc("GET /api/health", app.handleHealth)
	mux.HandleFunc("GET /icon.png", app.handleIcon)
	mux.HandleFunc("GET /setup", app.handleSetupPage)
	mux.HandleFunc("POST /api/setup", app.handleSetup)
	mux.HandleFunc("POST /api/login", app.handleLogin)
	mux.HandleFunc("POST /api/logout", app.handleLogout)
	mux.HandleFunc("POST /api/client/register", app.authAPI(app.handleRegister))
	mux.HandleFunc("POST /api/client/heartbeat", app.handleHeartbeat)
	mux.HandleFunc("GET /api/client/projects", app.authClient(app.handleClientListProjects))
	mux.HandleFunc("POST /api/client/projects", app.authClient(app.handleClientCreateProject))
	mux.HandleFunc("GET /api/client/projects/{id}", app.authClient(app.handleClientGetProject))
	mux.HandleFunc("PUT /api/client/projects/{id}", app.authClient(app.handleClientUpdateProject))
	mux.HandleFunc("DELETE /api/client/projects/{id}", app.authClient(app.handleClientDeleteProject))
	mux.HandleFunc("GET /api/client/assignments", app.authClient(app.handleClientAssignments))
	mux.HandleFunc("POST /api/client/assignments/{id}/ack", app.authClient(app.handleClientAckAssignment))
	mux.HandleFunc("PUT /api/client/executions/{id}", app.authClient(app.handleClientStartExecution))
	mux.HandleFunc("POST /api/client/executions/{id}/logs", app.authClient(app.handleClientExecutionLogs))
	mux.HandleFunc("POST /api/client/executions/{id}/finish", app.authClient(app.handleClientFinishExecution))
	mux.HandleFunc("GET /api/clients", app.authAPI(app.handleClients))
	mux.HandleFunc("GET /api/stats", app.authAPI(app.handleStats))
	mux.HandleFunc("GET /api/projects", app.authAPI(app.handleListProjects))
	mux.HandleFunc("POST /api/projects", app.authAPI(app.handleCreateProject))
	mux.HandleFunc("GET /api/projects/{id}", app.authAPI(app.handleGetProject))
	mux.HandleFunc("PUT /api/projects/{id}", app.authAPI(app.handleUpdateProject))
	mux.HandleFunc("POST /api/projects/{id}/send", app.authAPI(app.handleSendProject))
	mux.HandleFunc("GET /api/executions", app.authAPI(app.handleListExecutions))
	mux.HandleFunc("GET /api/executions/{id}", app.authAPI(app.handleGetExecution))
	mux.HandleFunc("POST /api/executions/{id}/cancel", app.authAdmin(app.handleCancelExecution))
	mux.HandleFunc("GET /api/logs", app.authAPI(app.handleListLogs))
	mux.HandleFunc("GET /api/me", app.authAPI(app.handleMe))
	mux.HandleFunc("GET /api/users", app.authAdmin(app.handleListUsers))
	mux.HandleFunc("POST /api/users", app.authAdmin(app.handleCreateUser))
	mux.HandleFunc("DELETE /api/users/{username}", app.authAdmin(app.handleDeleteUser))
	mux.HandleFunc("POST /api/users/{username}/reset-password", app.authAdmin(app.handleResetPassword))
	mux.HandleFunc("GET /api/fnos-bindings", app.authAdmin(app.handleListFnosBindings))
	mux.HandleFunc("DELETE /api/fnos-bindings/{uid}", app.authAdmin(app.handleUnbindFnos))
	mux.HandleFunc("GET /login", app.handleLoginPage)
	mux.HandleFunc("GET /editor", app.authPage(app.handleEditor))
	mux.HandleFunc("GET /", app.authPage(app.handleIndex))

	gatewayHandler := http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		// fnOS 网关可能用 dash 格式（cyberzero-litemind-main）或 dot 格式（cyberzero.litemind）
		// 转发请求，这里同时兼容两种前缀，优先匹配当前前缀。
		p := r.URL.Path
		switch {
		case strings.HasPrefix(p, gatewayPrefix):
			p = strings.TrimPrefix(p, gatewayPrefix)
		case strings.HasPrefix(p, legacyGatewayPrefix):
			p = strings.TrimPrefix(p, legacyGatewayPrefix)
		case strings.HasPrefix(p, "/app/"):
			// 兜底：飞牛可能用任意 dash 变体前缀，统一 trim 掉 "/app/<段>"
			if idx := strings.IndexByte(p[5:], '/'); idx >= 0 {
				p = p[5+idx:]
			} else {
				p = "/"
			}
		}
		if p == "" {
			p = "/"
		}
		r.URL.Path = p
		ctx := context.WithValue(r.Context(), gatewayContextKey{}, true)
		mux.ServeHTTP(w, r.WithContext(ctx))
	})

	if dest := os.Getenv("TRIM_APPDEST"); dest != "" {
		sockPath := filepath.Join(dest, "app.sock")
		_ = os.Remove(sockPath)
		if ln, err := net.Listen("unix", sockPath); err != nil {
			log.Printf("网关 Socket 监听失败: %v", err)
		} else {
			_ = os.Chmod(sockPath, 0o666)
			log.Printf("网关 Socket: %s（前缀 %s，使用飞牛账号登录）", sockPath, gatewayPrefix)
			gwSrv := &http.Server{
				Handler:           withLogging(gatewayHandler),
				ReadHeaderTimeout: 10 * time.Second,
			}
			go func() {
				if err := gwSrv.Serve(ln); err != nil && !errors.Is(err, http.ErrServerClosed) {
					log.Printf("网关服务退出: %v", err)
				}
			}()
		}
	}

	srv := &http.Server{
		Addr:              ":" + port,
		Handler:           withLogging(mux),
		ReadHeaderTimeout: 10 * time.Second,
	}
	log.Fatal(srv.ListenAndServe())
}
