package main

import (
	"context"
	"crypto/rand"
	"crypto/sha256"
	"crypto/subtle"
	_ "embed"
	"encoding/base64"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"html"
	"io"
	"log"
	"net"
	"net/http"
	"net/url"
	"os"
	"path/filepath"
	"sort"
	"strconv"
	"strings"
	"sync"
	"time"
)

var (
	// appVersion 可通过 go build -ldflags "-X main.appVersion=0.1.15" 注入
	appVersion   = "0.1.46"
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
	// Activity 由客户端心跳上报：idle 闲置 / automation 自动化任务中 / manual 人工任务中。
	Activity       string    `json:"activity,omitempty"`
	ActivityDetail string    `json:"activityDetail,omitempty"`
	ActivityAt     time.Time `json:"activityAt,omitempty"`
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
	ClientName  string    `json:"clientName,omitempty"`
	Loops       int       `json:"loops"`
	CurrentLoop int       `json:"currentLoop,omitempty"`
	CurrentStep string    `json:"currentStep,omitempty"`
	Status      string    `json:"status"`
	ConfirmMode string    `json:"confirmMode,omitempty"`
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

// register 注册或更新客户端记录，返回客户端信息的「副本」。
// 不能把内部的 *Client 传出锁外：heartbeat 会在其他 goroutine 中同时写 LastSeen/LastIP 等字段，
// 传指针会造成数据竞争（-race 必然报警，极端情况读到撕裂的字符串）。
func (s *Store) register(req registerRequest, ip string) (Client, error) {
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
				return Client{}, err
			}
			return *c, nil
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
		return Client{}, err
	}
	return *c, nil
}

// heartbeat 更新客户端最后心跳时间。返回客户端信息的「副本」、是否找到，
// 以及本次心跳是否为“离线→在线”的状态翻转（此前 LastSeen 为零或距上次心跳超过 90 秒），供上层写日志。
// 返回副本而不是内部指针，避免调用方在锁外读取时与心跳写入并发。
func (s *Store) heartbeat(token, ip, activity, activityDetail string) (Client, bool, bool) {
	s.mu.Lock()
	defer s.mu.Unlock()

	now := time.Now()
	for _, c := range s.state.Clients {
		if subtle.ConstantTimeCompare([]byte(c.Token), []byte(token)) == 1 {
			prev := c.LastSeen
			c.LastSeen = now
			c.LastIP = ip
			if activity != "" {
				c.Activity = activity
				c.ActivityDetail = activityDetail
				c.ActivityAt = now
			}
			_ = s.saveLocked()
			fresh := prev.IsZero() || now.Sub(prev) > 90*time.Second
			return *c, true, fresh
		}
	}
	return Client{}, false, false
}

// clientByToken 按 token 查客户端，返回副本（理由同 register）。
func (s *Store) clientByToken(token string) (Client, bool) {
	s.mu.Lock()
	defer s.mu.Unlock()

	for _, c := range s.state.Clients {
		if subtle.ConstantTimeCompare([]byte(c.Token), []byte(token)) == 1 {
			return *c, true
		}
	}
	return Client{}, false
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
	// Activity：idle 闲置 / automation 自动化任务中 / manual 人工任务中。
	// 超过 90 秒没有心跳上报的活动视为失效，避免客户端异常退出后一直显示“任务中”。
	Activity       string `json:"activity"`
	ActivityDetail string `json:"activityDetail,omitempty"`
	// TaskActive / TaskLabel 由多路上报信息聚合得出，终端页据此显示「闲置 / 任务中」。
	TaskActive bool   `json:"taskActive"`
	TaskLabel  string `json:"taskLabel,omitempty"`
}

// clientActivity 返回客户端当前有效活动；心跳超时或未上报过一律按闲置处理。
func clientActivity(c *Client, now time.Time) (string, string) {
	if c.Activity == "" || c.ActivityAt.IsZero() || now.Sub(c.ActivityAt) > 90*time.Second {
		return "idle", ""
	}
	return c.Activity, c.ActivityDetail
}

func (s *Store) clients() []clientView {
	s.mu.Lock()
	defer s.mu.Unlock()

	out := make([]clientView, 0, len(s.state.Clients))
	now := time.Now()
	for _, c := range s.state.Clients {
		activity, detail := clientActivity(c, now)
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

			Activity:       activity,
			ActivityDetail: detail,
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
// maxConcurrent 为每客户端并发上限：busy 任务数已达上限的客户端跳过（任务排队等待，不抢占键鼠资源）。
func (s *Store) sendProject(projectID string, clientIDs []string, loops int, maxConcurrent int) (int, error) {
	s.mu.Lock()
	defer s.mu.Unlock()

	if maxConcurrent <= 0 {
		maxConcurrent = 1
	}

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
	// 统计每台客户端当前 busy（accepted/running/waiting_review）的任务数，45 秒无心跳的僵尸不计。
	busyCutoff := now.Add(-45 * time.Second)
	busyCount := make(map[string]int)
	for _, a := range s.state.Assignments {
		switch a.Status {
		case "accepted", "running", "waiting_review":
		default:
			continue
		}
		if a.UpdatedAt.Before(busyCutoff) {
			continue
		}
		busyCount[a.ClientID]++
	}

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
		// 多终端协同调度：该客户端 busy 任务数已达并发上限，跳过下发，避免资源争用。
		if busyCount[id] >= maxConcurrent {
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
			ClientName:  firstNonEmpty(client.Name, client.Hostname, id),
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

// updateAssignmentProgress 更新 assignment 的 CurrentLoop / CurrentStep，同时从 Client 名填充 ClientName。
func (s *Store) updateAssignmentProgress(assignmentID string, currentLoop int, status string, currentStep string) error {
	s.mu.Lock()
	defer s.mu.Unlock()

	now := time.Now()
	for _, a := range s.state.Assignments {
		if a.ID == assignmentID {
			if currentLoop >= 0 {
				a.CurrentLoop = currentLoop
			}
			a.CurrentStep = currentStep
			if status != "" {
				a.Status = status
			}
			if a.ClientName == "" {
				for _, c := range s.state.Clients {
					if c.ID == a.ClientID {
						a.ClientName = firstNonEmpty(c.Name, c.Hostname, c.ID)
						break
					}
				}
			}
			a.UpdatedAt = now
			return s.saveLocked()
		}
	}
	return errors.New("assignment 不存在")
}

// activeAssignmentsForProject 返回项目的远程任务摘要（管理端卡片实时状态用）：
// 未结束的任务实时显示；刚结束的任务保留一小段时间显示“任务结束”，随后自动切到“闲置”。
func (s *Store) activeAssignmentsForProject(projectID string) []Assignment {
	s.mu.Lock()
	defer s.mu.Unlock()

	// 结束状态保留 20 秒，让卡片能显示“任务结束”，超时后任务断开终端、卡片回到闲置。
	cutoff := time.Now().Add(-20 * time.Second)
	// 未结束任务若 45 秒没有任何进度心跳（客户端每 10 秒上报一次），
	// 说明客户端已断连或异常退出，直接回收，避免卡片永远卡在“任务开始”。
	staleCutoff := time.Now().Add(-45 * time.Second)
	var out []Assignment
	for _, a := range s.state.Assignments {
		if a.ProjectID != projectID {
			continue
		}
		finished := a.Status == "done" || a.Status == "canceled" || a.Status == "cancelled" ||
			a.Status == "failed" || a.Status == "declined" || a.Status == "error"
		if finished && a.UpdatedAt.Before(cutoff) {
			continue
		}
		if !finished && a.UpdatedAt.Before(staleCutoff) {
			continue
		}
		if a.ClientName == "" {
			for _, c := range s.state.Clients {
				if c.ID == a.ClientID {
					a.ClientName = firstNonEmpty(c.Name, c.Hostname, c.ID)
					break
				}
			}
		}
		out = append(out, *a)
	}
	return out
}

// busyAssignments 返回近期仍在执行的远程任务客户端集合（clientID → 状态标签）。
// pending 只是等待确认，不计为任务中。
func (s *Store) busyAssignments(since time.Time) map[string]string {
	s.mu.Lock()
	defer s.mu.Unlock()

	out := map[string]string{}
	for _, a := range s.state.Assignments {
		switch a.Status {
		case "accepted", "running", "waiting_review":
		default:
			continue
		}
		if a.UpdatedAt.Before(since) {
			continue // 心跳早已停止的僵尸任务不算
		}
		if _, ok := out[a.ClientID]; !ok {
			out[a.ClientID] = "自动化任务中"
		}
	}
	return out
}

// stopAssignmentByAdmin 管理端停止远程任务：将未结束的 assignment 标记为 canceled，
// 客户端下一次心跳会收到停止指令并取消当前流程（等同客户端按 Esc）。
func (s *Store) stopAssignmentByAdmin(id string) bool {
	s.mu.Lock()
	defer s.mu.Unlock()

	for _, a := range s.state.Assignments {
		if a.ID != id {
			continue
		}
		switch a.Status {
		case "pending", "accepted", "running", "waiting_review":
			a.Status = "canceled"
			a.UpdatedAt = time.Now()
			_ = s.saveLocked()
			return true
		default:
			return false
		}
	}
	return false
}

// cancelRequestsForClient 返回最近 since 内被停止、需要客户端取消执行的 assignment ID。
func (s *Store) cancelRequestsForClient(clientID string, since time.Duration) []string {
	s.mu.Lock()
	defer s.mu.Unlock()

	cutoff := time.Now().Add(-since)
	var ids []string
	for _, a := range s.state.Assignments {
		if a.ClientID == clientID && a.Status == "canceled" && a.UpdatedAt.After(cutoff) {
			ids = append(ids, a.ID)
		}
	}
	return ids
}

func (s *Store) ackAssignment(clientID, id, status, confirmMode string) bool {
	s.mu.Lock()
	defer s.mu.Unlock()

	for _, a := range s.state.Assignments {
		if a.ID != id || a.ClientID != clientID {
			continue
		}
		if a.Status == status {
			// 幂等：客户端可能重复回传同一最终状态（RunProjectAsync 收尾与远程入口各 ack 一次），
			// 第二次直接视为成功，避免误报“远程任务状态回传失败”。
			return true
		}
		if a.Status == "pending" {
			if status != "accepted" && status != "declined" {
				return false
			}
		} else if a.Status == "accepted" || a.Status == "running" {
			if status != "waiting_review" && status != "done" && status != "failed" && status != "canceled" {
				return false
			}
		} else if a.Status == "waiting_review" {
			if status != "running" && status != "done" && status != "failed" && status != "canceled" {
				return false
			}
		} else {
			return false
		}
		a.Status = status
		if status == "accepted" {
			a.ConfirmMode = confirmMode
		}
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

type clientPackageInfo struct {
	Name       string    `json:"name"`
	Version    string    `json:"version"`
	Platform   string    `json:"platform"`
	Arch       string    `json:"arch"`
	Size       int64     `json:"size"`
	ModifiedAt time.Time `json:"modifiedAt"`
	Path       string    `json:"-"`
}

type clientReleaseAsset struct {
	Name               string `json:"name"`
	Size               int64  `json:"size"`
	BrowserDownloadURL string `json:"browser_download_url"`
}

type clientRelease struct {
	Draft      bool                 `json:"draft"`
	Prerelease bool                 `json:"prerelease"`
	Assets     []clientReleaseAsset `json:"assets"`
}

type clientPullStatus struct {
	Status     string `json:"status"`
	FileName   string `json:"fileName,omitempty"`
	Message    string `json:"message"`
	Downloaded int64  `json:"downloaded"`
	Total      int64  `json:"total"`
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

	settingsPath string
	settingsMu   sync.Mutex
	settings     serverSettings

	clientPullMu     sync.Mutex
	clientPull       clientPullStatus
	// pullNetwork 记录最近一次客户端拉取实际使用的网络：proxy（代理）/ direct（本地直连）。
	pullNetwork      string
	clientReleaseURL string

	// 版本检测：缓存最近一次的检测结果，并记录已提示过的版本，避免重复刷日志。
	updateMu       sync.Mutex
	updateCheck    updateCheckStatus
	notifiedServer string
	notifiedClient string

	// 服务器识别实时统计：视觉/文字识别每次调用的耗时与命中情况。
	telemetry *telemetry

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

const (
	clientReleasesAPI    = "https://api.github.com/repos/magicindex/LiteMind/releases?per_page=100"
	maxClientPackageSize = int64(512 << 20)
)

// parseClientPackageName 解析 LiteMind.Client-版本-平台-架构.扩展名，供后续 macOS/Linux 资产直接复用。
func parseClientPackageName(name string) (platform, arch, version string, ok bool) {
	lower := strings.ToLower(name)
	if name != filepath.Base(name) || !strings.HasPrefix(lower, "litemind.client") {
		return "", "", "", false
	}
	extension := ""
	for _, candidate := range []string{".tar.gz", ".appimage", ".exe", ".dmg", ".pkg", ".zip", ".deb", ".rpm"} {
		if strings.HasSuffix(lower, candidate) {
			extension = candidate
			break
		}
	}
	if extension == "" {
		return "", "", "", false
	}
	stem := name[:len(name)-len(extension)]
	parts := strings.Split(stem, "-")
	if len(parts) < 4 {
		return "", "", "", false
	}
	version = strings.Join(parts[1:len(parts)-2], "-")
	if version == "" {
		return "", "", "", false
	}
	switch strings.ToLower(parts[len(parts)-2]) {
	case "win", "windows":
		platform = "windows"
		if extension != ".exe" {
			return "", "", "", false
		}
	case "mac", "macos", "darwin":
		platform = "macos"
		if extension != ".dmg" && extension != ".pkg" && extension != ".zip" {
			return "", "", "", false
		}
	case "linux":
		platform = "linux"
		if extension != ".appimage" && extension != ".deb" && extension != ".rpm" && extension != ".tar.gz" && extension != ".zip" {
			return "", "", "", false
		}
	default:
		return "", "", "", false
	}
	switch strings.ToLower(parts[len(parts)-1]) {
	case "x64", "amd64", "x86_64":
		arch = "x64"
	case "arm64", "aarch64":
		arch = "arm64"
	case "x86":
		arch = "x86"
	default:
		return "", "", "", false
	}
	return platform, arch, version, true
}

func validClientPackageName(name string) bool {
	_, _, _, ok := parseClientPackageName(name)
	return ok
}

func compareClientPackageVersions(a, b string) int {
	aParts := strings.Split(a, ".")
	bParts := strings.Split(b, ".")
	length := len(aParts)
	if len(bParts) > length {
		length = len(bParts)
	}
	for i := 0; i < length; i++ {
		aNumber, bNumber := 0, 0
		if i < len(aParts) {
			aNumber, _ = strconv.Atoi(aParts[i])
		}
		if i < len(bParts) {
			bNumber, _ = strconv.Atoi(bParts[i])
		}
		if aNumber > bNumber {
			return 1
		}
		if aNumber < bNumber {
			return -1
		}
	}
	return strings.Compare(a, b)
}

// clientPackageDirs 按优先级返回客户端目录：显式配置、程序目录、应用目录、数据目录。
func (a *App) clientPackageDirs() []string {
	candidates := []string{}
	if d := strings.TrimSpace(os.Getenv("LITEMIND_CLIENT_DIR")); d != "" {
		candidates = append(candidates, d)
	}
	if exe, err := os.Executable(); err == nil {
		candidates = append(candidates, filepath.Join(filepath.Dir(exe), "client"))
	}
	if d := strings.TrimSpace(os.Getenv("TRIM_APPDEST")); d != "" {
		candidates = append(candidates, filepath.Join(d, "client"))
	}
	if a.store != nil && a.store.path != "" {
		candidates = append(candidates, filepath.Join(filepath.Dir(a.store.path), "client"))
	}
	seen := make(map[string]bool, len(candidates))
	dirs := make([]string, 0, len(candidates))
	for _, d := range candidates {
		d = filepath.Clean(d)
		if !seen[d] {
			seen[d] = true
			dirs = append(dirs, d)
		}
	}
	return dirs
}

func (a *App) clientPackages() []clientPackageInfo {
	byName := make(map[string]clientPackageInfo)
	for _, dir := range a.clientPackageDirs() {
		entries, err := os.ReadDir(dir)
		if err != nil {
			continue
		}
		for _, entry := range entries {
			if entry.IsDir() || !validClientPackageName(entry.Name()) {
				continue
			}
			info, err := entry.Info()
			if err != nil {
				continue
			}
			platform, arch, version, _ := parseClientPackageName(entry.Name())
			item := clientPackageInfo{
				Name:       entry.Name(),
				Version:    version,
				Platform:   platform,
				Arch:       arch,
				Size:       info.Size(),
				ModifiedAt: info.ModTime(),
				Path:       filepath.Join(dir, entry.Name()),
			}
			if old, ok := byName[item.Name]; !ok || item.ModifiedAt.After(old.ModifiedAt) {
				byName[item.Name] = item
			}
		}
	}
	packages := make([]clientPackageInfo, 0, len(byName))
	for _, item := range byName {
		packages = append(packages, item)
	}
	sort.Slice(packages, func(i, j int) bool {
		if compared := compareClientPackageVersions(packages[i].Version, packages[j].Version); compared != 0 {
			return compared > 0
		}
		if packages[i].ModifiedAt.Equal(packages[j].ModifiedAt) {
			return packages[i].Name > packages[j].Name
		}
		return packages[i].ModifiedAt.After(packages[j].ModifiedAt)
	})
	return packages
}

func (a *App) clientPackageByName(name string) (clientPackageInfo, bool) {
	if !validClientPackageName(name) {
		return clientPackageInfo{}, false
	}
	for _, item := range a.clientPackages() {
		if item.Name == name {
			return item, true
		}
	}
	return clientPackageInfo{}, false
}

func serveClientPackage(w http.ResponseWriter, r *http.Request, item clientPackageInfo) {
	w.Header().Set("Content-Type", "application/octet-stream")
	w.Header().Set("Content-Length", fmt.Sprint(item.Size))
	w.Header().Set("Content-Disposition", fmt.Sprintf(`attachment; filename="%s"`, item.Name))
	http.ServeFile(w, r, item.Path)
}

// handleClientDownload 默认下载所有安装包中的最高版本；也可按平台、架构下载该分类最高版本。
func (a *App) handleClientDownload(w http.ResponseWriter, r *http.Request) {
	platform := strings.ToLower(strings.TrimSpace(r.URL.Query().Get("platform")))
	arch := strings.ToLower(strings.TrimSpace(r.URL.Query().Get("arch")))
	if platform != "" && platform != "windows" && platform != "macos" && platform != "linux" {
		writeJSON(w, http.StatusBadRequest, map[string]any{"error": "platform 只能为 windows/macos/linux"})
		return
	}
	if arch != "" && arch != "x64" && arch != "arm64" && arch != "x86" {
		writeJSON(w, http.StatusBadRequest, map[string]any{"error": "arch 只能为 x64/arm64/x86"})
		return
	}
	if platform == "" && arch != "" {
		writeJSON(w, http.StatusBadRequest, map[string]any{"error": "指定 arch 时必须同时指定 platform"})
		return
	}
	for _, item := range a.clientPackages() {
		if platform != "" && item.Platform != platform {
			continue
		}
		if arch != "" && item.Arch != arch {
			continue
		}
		serveClientPackage(w, r, item)
		return
	}
	message := "服务器暂未包含客户端安装包，请在客户端页面从 GitHub 拉取"
	if platform != "" {
		message = "所选平台和架构暂无客户端安装包，请在客户端页面从 GitHub 拉取"
	}
	writeJSON(w, http.StatusNotFound, map[string]any{"error": message})
}

func (a *App) clientPullSnapshot() clientPullStatus {
	a.clientPullMu.Lock()
	defer a.clientPullMu.Unlock()
	status := a.clientPull
	if status.Status == "" {
		status.Status = "idle"
	}
	return status
}

func (a *App) handleListClientPackages(w http.ResponseWriter, r *http.Request) {
	writeJSON(w, http.StatusOK, map[string]any{
		"packages": a.clientPackages(),
		"pull":     a.clientPullSnapshot(),
		"github":   "https://github.com/magicindex/LiteMind/releases",
	})
}

func (a *App) handleDownloadClientPackage(w http.ResponseWriter, r *http.Request) {
	item, ok := a.clientPackageByName(r.PathValue("name"))
	if !ok {
		writeJSON(w, http.StatusNotFound, map[string]any{"error": "客户端安装包不存在"})
		return
	}
	serveClientPackage(w, r, item)
}

func (a *App) handleDeleteClientPackage(w http.ResponseWriter, r *http.Request) {
	name := r.PathValue("name")
	if !validClientPackageName(name) {
		writeJSON(w, http.StatusBadRequest, map[string]any{"error": "客户端文件名不正确"})
		return
	}
	a.clientPullMu.Lock()
	busy := a.clientPull.Status == "running" && a.clientPull.FileName == name
	a.clientPullMu.Unlock()
	if busy {
		writeJSON(w, http.StatusConflict, map[string]any{"error": "该客户端正在下载，不能删除"})
		return
	}
	deleted := false
	for _, dir := range a.clientPackageDirs() {
		path := filepath.Join(dir, name)
		if info, err := os.Stat(path); err != nil || info.IsDir() {
			continue
		}
		if err := os.Remove(path); err != nil {
			writeJSON(w, http.StatusInternalServerError, map[string]any{"error": "删除失败：" + err.Error()})
			return
		}
		deleted = true
	}
	if !deleted {
		writeJSON(w, http.StatusNotFound, map[string]any{"error": "客户端安装包不存在"})
		return
	}
	writeJSON(w, http.StatusOK, map[string]any{"ok": true})
}

func (a *App) handlePullClientPackage(w http.ResponseWriter, r *http.Request) {
	a.clientPullMu.Lock()
	if a.clientPull.Status == "running" {
		status := a.clientPull
		a.clientPullMu.Unlock()
		writeJSON(w, http.StatusAccepted, map[string]any{"ok": true, "pull": status})
		return
	}
	dirs := a.clientPackageDirs()
	if len(dirs) == 0 {
		a.clientPullMu.Unlock()
		writeJSON(w, http.StatusInternalServerError, map[string]any{"error": "无法确定客户端保存目录"})
		return
	}
	a.clientPull = clientPullStatus{Status: "running", Message: "正在查询 GitHub 最新客户端..."}
	a.pullNetwork = ""
	status := a.clientPull
	a.clientPullMu.Unlock()
	go a.runClientPackagePull(dirs[0])
	writeJSON(w, http.StatusAccepted, map[string]any{"ok": true, "pull": status})
}

func (a *App) runClientPackagePull(dir string) {
	if err := a.pullLatestClientPackage(dir); err != nil {
		a.clientPullMu.Lock()
		a.clientPull.Status = "failed"
		a.clientPull.Message = "拉取失败：" + err.Error()
		a.clientPullMu.Unlock()
	}
}

// githubChannel 表示访问 GitHub 的一条网络通道；配置代理时按「先代理、后本地直连」排列。
type githubChannel struct {
	proxy string
	label string
}

// githubChannels 返回访问 GitHub 的顺序：配置了代理就先走代理，代理不可用时再回落本地网络直连。
func (a *App) githubChannels() []githubChannel {
	proxy := a.currentProxy()
	if proxy == "" {
		return []githubChannel{{proxy: "", label: "本地网络直连"}}
	}
	return []githubChannel{
		{proxy: proxy, label: "代理 " + maskProxy(proxy)},
		{proxy: "", label: "本地网络直连"},
	}
}

// setClientPullMessage 更新拉取进度文案，供后台协程安全调用。
func (a *App) setClientPullMessage(msg string) {
	a.clientPullMu.Lock()
	a.clientPull.Message = msg
	a.clientPullMu.Unlock()
}

// fetchClientReleases 查询 GitHub 发布列表：代理优先，代理不通时自动改用本地网络直连并给出说明。
func (a *App) fetchClientReleases(releaseURL string) ([]clientRelease, error) {
	channels := a.githubChannels()
	var failures []string
	for _, ch := range channels {
		switch {
		case ch.proxy != "":
			a.setClientPullMessage(fmt.Sprintf("正在经%s查询 GitHub 最新客户端...", ch.label))
		case len(failures) > 0:
			a.setClientPullMessage("代理不可用，已切换到本地网络直连查询 GitHub...")
		}
		client := newGitHubHTTPClient(ch.proxy, 30*time.Second)
		var res *http.Response
		var err error
		// 每条通道最多重试 3 次，覆盖偶发的连接重置 / unexpected EOF。
		for attempt := 1; attempt <= 3; attempt++ {
			var req *http.Request
			req, err = http.NewRequest(http.MethodGet, releaseURL, nil)
			if err != nil {
				return nil, err
			}
			req.Header.Set("Accept", "application/vnd.github+json")
			req.Header.Set("User-Agent", "LiteMind-Server/"+appVersion)
			res, err = client.Do(req)
			if err == nil || attempt == 3 {
				break
			}
			a.setClientPullMessage(fmt.Sprintf("连接 GitHub 失败（%s），正在重试（%d/3）...", ch.label, attempt+1))
			time.Sleep(time.Duration(attempt) * time.Second)
		}
		if err != nil {
			failures = append(failures, githubNetworkError("查询发布信息", err, ch.proxy).Error())
			continue
		}
		var releases []clientRelease
		decodeErr := json.NewDecoder(io.LimitReader(res.Body, 8<<20)).Decode(&releases)
		statusCode := res.StatusCode
		res.Body.Close()
		if statusCode != http.StatusOK {
			failures = append(failures, fmt.Sprintf("查询发布信息失败（%s）：HTTP %d", ch.label, statusCode))
			continue
		}
		if decodeErr != nil {
			return nil, fmt.Errorf("解析 GitHub 发布信息失败：%w", decodeErr)
		}
		a.clientPullMu.Lock()
		if ch.proxy != "" {
			a.pullNetwork = "proxy"
		} else {
			a.pullNetwork = "direct"
		}
		a.clientPullMu.Unlock()
		return releases, nil
	}
	return nil, errors.New(strings.Join(failures, "；"))
}

func (a *App) pullLatestClientPackage(dir string) error {
	releaseURL := a.clientReleaseURL
	if releaseURL == "" {
		releaseURL = clientReleasesAPI
	}
	releases, err := a.fetchClientReleases(releaseURL)
	if err != nil {
		return err
	}
	latest := make(map[string]clientReleaseAsset)
	for _, release := range releases {
		if release.Draft || release.Prerelease {
			continue
		}
		for _, candidate := range release.Assets {
			platform, arch, _, ok := parseClientPackageName(candidate.Name)
			if !ok || candidate.BrowserDownloadURL == "" {
				continue
			}
			key := platform + "/" + arch
			if _, exists := latest[key]; !exists {
				latest[key] = candidate
			}
		}
	}
	assets := make([]clientReleaseAsset, 0, len(latest))
	for _, asset := range latest {
		if asset.Size > maxClientPackageSize {
			return fmt.Errorf("客户端 %s 超过 512 MB 限制", asset.Name)
		}
		assets = append(assets, asset)
	}
	if len(assets) == 0 {
		return errors.New("GitHub 发布中没有受支持的客户端安装包")
	}
	sort.Slice(assets, func(i, j int) bool { return assets[i].Name < assets[j].Name })
	existing := make(map[string]int64)
	for _, item := range a.clientPackages() {
		existing[item.Name] = item.Size
	}
	pending := make([]clientReleaseAsset, 0, len(assets))
	var existingSize int64
	for _, asset := range assets {
		if size, ok := existing[asset.Name]; ok {
			existingSize += size
			continue
		}
		pending = append(pending, asset)
	}
	if len(pending) == 0 {
		a.clientPullMu.Lock()
		a.clientPull.Status = "done"
		a.clientPull.Downloaded = existingSize
		a.clientPull.Total = existingSize
		a.clientPull.Message = "各平台客户端均已是最新版本，无需重复下载"
		a.clientPullMu.Unlock()
		return nil
	}
	if err := os.MkdirAll(dir, 0o755); err != nil {
		return fmt.Errorf("创建客户端目录失败：%w", err)
	}
	for i, asset := range pending {
		if _, err := a.downloadClientPackage(dir, asset, i+1, len(pending)); err != nil {
			return err
		}
	}
	a.clientPullMu.Lock()
	a.clientPull.Status = "done"
	a.clientPull.Message = fmt.Sprintf("下载完成，共新增 %d 个客户端安装包%s", len(pending), a.pullChannelNote())
	a.clientPullMu.Unlock()
	return nil
}

// pullChannelNote 说明本次下载实际走的网络：代理优先，失败后回落本地直连。
func (a *App) pullChannelNote() string {
	proxy := a.currentProxy()
	if proxy == "" {
		return "（本地网络直连）"
	}
	used := a.pullNetwork
	switch used {
	case "direct":
		return fmt.Sprintf("（代理 %s 不可用，已改用本地网络直连）", maskProxy(proxy))
	case "proxy":
		return "（经代理下载）"
	default:
		return ""
	}
}

func (a *App) downloadClientPackage(dir string, asset clientReleaseAsset, index, count int) (string, error) {
	a.clientPullMu.Lock()
	a.clientPull.FileName = asset.Name
	a.clientPull.Downloaded = 0
	a.clientPull.Total = asset.Size
	a.clientPullMu.Unlock()
	channels := a.githubChannels()
	var failures []string
	for _, ch := range channels {
		switch {
		case ch.proxy != "":
			a.setClientPullMessage(fmt.Sprintf("准备下载 %s（%d/%d，经代理 %s）", asset.Name, index, count, ch.label))
		case len(failures) > 0:
			// 代理失败：明确提示已切换到本地网络直连，避免用户误以为一直卡在代理上
			a.setClientPullMessage(fmt.Sprintf("代理下载失败，已切换到本地网络直连重试 %s", asset.Name))
		default:
			a.setClientPullMessage(fmt.Sprintf("准备下载 %s（%d/%d，本地网络直连）", asset.Name, index, count))
		}
		client := newGitHubHTTPClient(ch.proxy, 20*time.Minute)
		var downloadRes *http.Response
		var err error
		for attempt := 1; attempt <= 2; attempt++ {
			var downloadReq *http.Request
			downloadReq, err = http.NewRequest(http.MethodGet, asset.BrowserDownloadURL, nil)
			if err != nil {
				return "", err
			}
			downloadReq.Header.Set("User-Agent", "LiteMind-Server/"+appVersion)
			downloadRes, err = client.Do(downloadReq)
			if err == nil || attempt == 2 {
				break
			}
			a.setClientPullMessage(fmt.Sprintf("下载中断（%s），正在重试 %s（%d/%d）", ch.label, asset.Name, index, count))
			time.Sleep(2 * time.Second)
		}
		if err != nil {
			failures = append(failures, githubNetworkError("下载客户端安装包", err, ch.proxy).Error())
			continue
		}
		if downloadRes.StatusCode != http.StatusOK {
			failures = append(failures, fmt.Sprintf("下载客户端安装包失败（%s）：HTTP %d", ch.label, downloadRes.StatusCode))
			downloadRes.Body.Close()
			continue
		}
		if err := a.saveClientPackageBody(dir, asset, downloadRes, index, count); err != nil {
			downloadRes.Body.Close()
			return "", err
		}
		a.clientPullMu.Lock()
		if ch.proxy != "" {
			a.pullNetwork = "proxy"
		} else {
			a.pullNetwork = "direct"
		}
		a.clientPullMu.Unlock()
		return ch.label, nil
	}
	return "", errors.New(strings.Join(failures, "；"))
}

// saveClientPackageBody 把 HTTP 响应流写入客户端目录，同时刷新下载进度。
func (a *App) saveClientPackageBody(dir string, asset clientReleaseAsset, downloadRes *http.Response, index, count int) error {
	total := downloadRes.ContentLength
	if total <= 0 {
		total = asset.Size
	}
	if total > maxClientPackageSize {
		return errors.New("客户端安装包超过 512 MB 限制")
	}
	a.clientPullMu.Lock()
	a.clientPull.Total = total
	a.clientPull.Message = fmt.Sprintf("正在下载 %s（%d/%d）", asset.Name, index, count)
	a.clientPullMu.Unlock()

	file, err := os.CreateTemp(dir, ".client-download-*")
	if err != nil {
		return fmt.Errorf("创建临时文件失败：%w", err)
	}
	tempPath := file.Name()
	defer os.Remove(tempPath)
	defer file.Close()
	buffer := make([]byte, 256*1024)
	var downloaded int64
	for {
		n, readErr := downloadRes.Body.Read(buffer)
		if n > 0 {
			if downloaded+int64(n) > maxClientPackageSize {
				return errors.New("客户端安装包超过 512 MB 限制")
			}
			written, writeErr := file.Write(buffer[:n])
			downloaded += int64(written)
			a.clientPullMu.Lock()
			a.clientPull.Downloaded = downloaded
			a.clientPullMu.Unlock()
			if writeErr != nil {
				return fmt.Errorf("写入客户端失败：%w", writeErr)
			}
			if written != n {
				return io.ErrShortWrite
			}
		}
		if readErr == io.EOF {
			break
		}
		if readErr != nil {
			return fmt.Errorf("读取下载数据失败：%w", readErr)
		}
	}
	if total > 0 && downloaded != total {
		return fmt.Errorf("下载不完整：已接收 %d / %d 字节", downloaded, total)
	}
	if err := file.Sync(); err != nil {
		return fmt.Errorf("保存客户端失败：%w", err)
	}
	if err := file.Close(); err != nil {
		return fmt.Errorf("关闭客户端文件失败：%w", err)
	}
	if err := os.Chmod(tempPath, 0o644); err != nil {
		return fmt.Errorf("设置客户端权限失败：%w", err)
	}
	if err := os.Rename(tempPath, filepath.Join(dir, asset.Name)); err != nil {
		return fmt.Errorf("写入客户端目录失败：%w", err)
	}
	a.clientPullMu.Lock()
	a.clientPull.Downloaded = downloaded
	a.clientPull.Total = downloaded
	a.clientPullMu.Unlock()
	return nil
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
	if err := json.NewDecoder(http.MaxBytesReader(w, r.Body, 16<<10)).Decode(&req); err != nil {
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
	// 登录接口未认证即可访问：限制请求体，避免超大 JSON 打满内存。
	if err := json.NewDecoder(http.MaxBytesReader(w, r.Body, 16<<10)).Decode(&req); err != nil {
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
	// 限制请求体大小：注册信息只有主机名/名称等短字段，超大请求体只会浪费内存。
	r.Body = http.MaxBytesReader(w, r.Body, 64<<10)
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
	a.onClientOnline(&c)
	// 把服务端「视觉识别」「文字识别」开关随注册响应带给客户端，客户端据此决定是否启用兜底。
	a.settingsMu.Lock()
	vision := a.settings.ServerVision
	ocr := a.settings.ServerOcr
	a.settingsMu.Unlock()
	writeJSON(w, http.StatusOK, map[string]any{
		"clientId":     c.ID,
		"token":        c.Token,
		"name":         c.Name,
		"serverVision": vision,
		"serverOcr":    ocr,
	})
}

func (a *App) handleHeartbeat(w http.ResponseWriter, r *http.Request) {
	token := r.Header.Get("X-Client-Token")
	if token == "" {
		writeJSON(w, http.StatusUnauthorized, map[string]any{"error": "缺少 X-Client-Token"})
		return
	}
	// 心跳体可选：progress 为远程任务进度，activity 为终端活动状态（idle/automation/manual）。
	// 限制大小：已注册客户端也可能发送超长 progress 数组，避免打满内存。
	r.Body = http.MaxBytesReader(w, r.Body, 256<<10)
	var body struct {
		Progress []struct {
			AssignmentID string `json:"assignmentId"`
			CurrentLoop  int    `json:"currentLoop"`
			Status       string `json:"status"`
			CurrentStep  string `json:"currentStep"`
		} `json:"progress"`
		Activity       string `json:"activity"`
		ActivityDetail string `json:"activityDetail"`
	}
	if r.ContentLength > 0 {
		_ = json.NewDecoder(r.Body).Decode(&body)
	}
	activity := normalizeClientActivity(body.Activity)
	c, found, fresh := a.store.heartbeat(token, clientIP(r), activity, truncateRunes(body.ActivityDetail, 120))
	if !found {
		writeJSON(w, http.StatusUnauthorized, map[string]any{"error": "token 无效"})
		return
	}
	if fresh {
		a.onClientOnline(&c)
	}

	for _, p := range body.Progress {
		if p.AssignmentID != "" {
			_ = a.store.updateAssignmentProgress(p.AssignmentID, p.CurrentLoop, p.Status, p.CurrentStep)
		}
	}

	writeJSON(w, http.StatusOK, map[string]any{
		"ok":     true,
		"time":   time.Now(),
		"cancel": a.store.cancelRequestsForClient(c.ID, 2*time.Minute),
	})
}

// handleStopAssignment 管理端停止远程主机当前流程：标记 assignment 为 canceled，
// 由客户端心跳领取停止指令并取消执行。
func (a *App) handleStopAssignment(w http.ResponseWriter, r *http.Request) {
	id := r.PathValue("id")
	if !a.store.stopAssignmentByAdmin(id) {
		writeJSON(w, http.StatusConflict, map[string]any{"error": "任务不存在或已结束"})
		return
	}
	writeJSON(w, http.StatusOK, map[string]any{"ok": true})
}

func (a *App) handleClients(w http.ResponseWriter, r *http.Request) {
	// 任务状态由上报信息聚合判断：心跳活动状态、未结束的远程任务、近期运行中的执行记录。
	// 任一命中即视为「任务中」，避免旧客户端未上报活动状态时永远显示闲置。
	since := time.Now().Add(-5 * time.Minute)
	views := a.store.clients()
	auto := a.store.busyAssignments(since)
	manual := a.executions.activeClients(since)
	for i := range views {
		label := ""
		if views[i].Activity == "automation" {
			label = "自动化任务中"
		} else if views[i].Activity == "manual" {
			label = "人工任务中"
		}
		if label == "" {
			label = auto[views[i].ID]
		}
		if label == "" {
			label = manual[views[i].ID]
		}
		views[i].TaskActive = label != ""
		views[i].TaskLabel = label
	}
	writeJSON(w, http.StatusOK, map[string]any{"clients": views})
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
	sent, err := a.store.sendProject(r.PathValue("id"), req.ClientIDs, loops, a.settings.MaxConcurrentPerClient)
	if err != nil {
		writeJSON(w, http.StatusBadRequest, map[string]any{"error": err.Error()})
		return
	}
	a.logSystem("info", fmt.Sprintf("向 %d 个客户端派发任务：%s（循环 %d 次，每端并发上限 %d）", sent, p.Name, loops, a.settings.MaxConcurrentPerClient))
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
		Mode   string `json:"mode"`
	}
	if err := json.NewDecoder(r.Body).Decode(&req); err != nil {
		writeJSON(w, http.StatusBadRequest, map[string]any{"error": "请求格式不正确"})
		return
	}
	status := strings.ToLower(strings.TrimSpace(req.Status))
	if status != "accepted" && status != "declined" && status != "running" && status != "waiting_review" && status != "done" && status != "failed" && status != "canceled" {
		writeJSON(w, http.StatusBadRequest, map[string]any{"error": "status 只能为 accepted/declined/running/waiting_review/done/failed/canceled"})
		return
	}
	mode := strings.ToLower(strings.TrimSpace(req.Mode))
	if mode != "" && mode != "manual" && mode != "auto" {
		writeJSON(w, http.StatusBadRequest, map[string]any{"error": "mode 只能为 manual/auto"})
		return
	}
	if status != "accepted" {
		mode = ""
	}
	client, ok := a.store.clientByToken(r.Header.Get("X-Client-Token"))
	if !ok {
		writeJSON(w, http.StatusUnauthorized, map[string]any{"error": "token 无效"})
		return
	}
	if !a.store.ackAssignment(client.ID, r.PathValue("id"), status, mode) {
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
	projects := a.store.projectsFor(owner, admin)
	type projectSummary struct {
		ID                string           `json:"id"`
		Name              string           `json:"name"`
		Owner             string           `json:"owner,omitempty"`
		Steps             []map[string]any `json:"steps"`
		UpdatedAt         time.Time        `json:"updatedAt"`
		ActiveAssignments []Assignment     `json:"activeAssignments"`
	}
	out := make([]projectSummary, 0, len(projects))
	for _, p := range projects {
		out = append(out, projectSummary{
			ID:                p.ID,
			Name:              p.Name,
			Owner:             p.Owner,
			Steps:             p.Steps,
			UpdatedAt:         p.UpdatedAt,
			ActiveAssignments: a.store.activeAssignmentsForProject(p.ID),
		})
	}
	writeJSON(w, http.StatusOK, map[string]any{"projects": out})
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

func (a *App) handleDeleteProject(w http.ResponseWriter, r *http.Request) {
	id := r.PathValue("id")
	if _, ok := a.store.projectFor(id, a.currentUsername(r), a.isAdmin(r)); !ok {
		writeJSON(w, http.StatusNotFound, map[string]any{"error": "项目不存在"})
		return
	}
	if !a.store.deleteProject(id) {
		writeJSON(w, http.StatusNotFound, map[string]any{"error": "项目不存在"})
		return
	}
	writeJSON(w, http.StatusOK, map[string]any{"ok": true})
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
	users := make([]map[string]any, 0, len(a.users))
	for _, u := range a.users {
		users = append(users, map[string]any{
			"username":  u.Username,
			"isAdmin":   u.IsAdmin,
			"createdAt": u.CreatedAt,
		})
	}
	a.mu.Unlock()
	sort.Slice(users, func(i, j int) bool {
		return users[i]["username"].(string) < users[j]["username"].(string)
	})
	// 先解锁再写响应：慢客户端不会因为持锁写 socket 而阻塞所有需要同一把锁的请求（心跳、执行上报）。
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
	// 锁内只做数据读写，解锁后再写响应：慢客户端不会持锁写 socket。
	status, resp := func() (int, map[string]any) {
		a.mu.Lock()
		defer a.mu.Unlock()
		if _, exists := a.users[username]; exists {
			return http.StatusConflict, map[string]any{"error": "用户名已存在"}
		}
		a.users[username] = &User{
			Username:     username,
			PasswordHash: hashPassword(req.Password),
			IsAdmin:      req.IsAdmin,
			CreatedAt:    time.Now(),
		}
		a.saveUsersLocked()
		log.Printf("用户管理：新增用户 %s（管理员=%v），操作人 %s", username, req.IsAdmin, operator)
		return http.StatusOK, map[string]any{"ok": true}
	}()
	writeJSON(w, status, resp)
}

func (a *App) handleDeleteUser(w http.ResponseWriter, r *http.Request) {
	username := r.PathValue("username")
	operator := a.currentUsername(r)
	if username == "" {
		writeJSON(w, http.StatusBadRequest, map[string]any{"error": "缺少用户名"})
		return
	}
	status, resp := func() (int, map[string]any) {
		a.mu.Lock()
		defer a.mu.Unlock()
		u, ok := a.users[username]
		if !ok {
			return http.StatusNotFound, map[string]any{"error": "用户不存在"}
		}
		if username == operator {
			return http.StatusForbidden, map[string]any{"error": "不能删除当前登录的账号"}
		}
		if u.IsAdmin {
			admins := 0
			for _, x := range a.users {
				if x.IsAdmin {
					admins++
				}
			}
			if admins <= 1 {
				return http.StatusForbidden, map[string]any{"error": "不能删除最后一个管理员账号"}
			}
		}
		delete(a.users, username)
		a.saveUsersLocked()
		log.Printf("用户管理：删除用户 %s，操作人 %s", username, operator)
		return http.StatusOK, map[string]any{"ok": true}
	}()
	writeJSON(w, status, resp)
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
	status, resp := func() (int, map[string]any) {
		a.mu.Lock()
		defer a.mu.Unlock()
		u, ok := a.users[username]
		if !ok {
			return http.StatusNotFound, map[string]any{"error": "用户不存在"}
		}
		u.PasswordHash = hashPassword(req.Password)
		a.saveUsersLocked()
		log.Printf("用户管理：重置用户 %s 的密码，操作人 %s", username, operator)
		return http.StatusOK, map[string]any{"ok": true}
	}()
	writeJSON(w, status, resp)
}

func (a *App) handleListFnosBindings(w http.ResponseWriter, r *http.Request) {
	list := func() []map[string]any {
		a.mu.Lock()
		defer a.mu.Unlock()
		snapshot := make([]map[string]any, 0, len(a.bindings))
		for _, b := range a.bindings {
			snapshot = append(snapshot, map[string]any{
				"uid":     b.UID,
				"name":    b.Name,
				"boundAt": b.BoundAt,
			})
		}
		return snapshot
	}()
	sort.Slice(list, func(i, j int) bool {
		return list[i]["boundAt"].(time.Time).Before(list[j]["boundAt"].(time.Time))
	})
	// 先解锁再写响应：慢客户端不会持锁写 socket。
	writeJSON(w, http.StatusOK, map[string]any{"bindings": list})
}

func (a *App) handleUnbindFnos(w http.ResponseWriter, r *http.Request) {
	uid := r.PathValue("uid")
	operator := a.currentUsername(r)
	if uid == "" {
		writeJSON(w, http.StatusBadRequest, map[string]any{"error": "缺少 uid"})
		return
	}
	status, resp := func() (int, map[string]any) {
		a.mu.Lock()
		defer a.mu.Unlock()
		if _, ok := a.bindings[uid]; !ok {
			return http.StatusNotFound, map[string]any{"error": "关联不存在"}
		}
		delete(a.bindings, uid)
		b, _ := json.MarshalIndent(a.bindings, "", "  ")
		tmp := a.bindPath + ".tmp"
		_ = os.WriteFile(tmp, b, 0o600)
		_ = os.Rename(tmp, a.bindPath)
		log.Printf("用户管理：解除飞牛账号关联 %s，操作人 %s", uid, operator)
		return http.StatusOK, map[string]any{"ok": true}
	}()
	writeJSON(w, status, resp)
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

// normalizeClientActivity 只接受三种已知状态，未知值一律按闲置处理。
func normalizeClientActivity(raw string) string {
	switch strings.ToLower(strings.TrimSpace(raw)) {
	case "automation", "manual":
		return strings.ToLower(strings.TrimSpace(raw))
	default:
		return "idle"
	}
}

// truncateRunes 按字符截断，避免把多字节中文切成半个字符。
func truncateRunes(s string, max int) string {
	runes := []rune(strings.TrimSpace(s))
	if len(runes) <= max {
		return string(runes)
	}
	return string(runes[:max])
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

// serverSettings 是保存在数据目录 settings.json 的服务端配置。
// GitHubProxy 仅用于服务端从 GitHub 拉取客户端安装包；
// ServerVision 为 true 时，客户端本地找图失败会把搜索区图与参考图发到本接口重算兜底。
type serverSettings struct {
	GitHubProxy  string `json:"githubProxy"`
	ServerVision bool   `json:"serverVision"`
	ServerOcr    bool   `json:"serverOcr"`
	// MaxConcurrentPerClient 每台客户端同时执行的远程任务上限，避免同一终端资源争用。
	// 默认 1：同一时刻只跑一个任务，新任务排队等待；调大可并行但可能争抢键鼠资源。
	MaxConcurrentPerClient int `json:"maxConcurrentPerClient"`
}

func loadServerSettings(dataDir string) (serverSettings, string) {
	path := filepath.Join(dataDir, "settings.json")
	var s serverSettings
	if b, err := os.ReadFile(path); err == nil {
		_ = json.Unmarshal(b, &s)
	}
	// 每客户端并发上限未配置时默认 1：同一终端同一时刻只跑一个远程任务，避免键鼠资源争用。
	if s.MaxConcurrentPerClient <= 0 {
		s.MaxConcurrentPerClient = 1
	}
	return s, path
}

func (a *App) saveServerSettings() error {
	a.settingsMu.Lock()
	defer a.settingsMu.Unlock()
	b, err := json.MarshalIndent(a.settings, "", "  ")
	if err != nil {
		return err
	}
	if err := os.MkdirAll(filepath.Dir(a.settingsPath), 0o755); err != nil {
		return err
	}
	tmp := a.settingsPath + ".tmp"
	if err := os.WriteFile(tmp, b, 0o600); err != nil {
		return err
	}
	return os.Rename(tmp, a.settingsPath)
}

// validateProxyURL 校验代理地址；空字符串表示直连。
func validateProxyURL(proxy string) error {
	if proxy == "" {
		return nil
	}
	u, err := url.Parse(proxy)
	if err != nil || u.Host == "" {
		return errors.New("代理地址格式不正确，例如 http://192.168.3.1:7890")
	}
	switch strings.ToLower(u.Scheme) {
	case "http", "https", "socks5", "socks5h":
		return nil
	default:
		return errors.New("代理协议只支持 http / https / socks5")
	}
}

func newGitHubHTTPClient(proxy string, timeout time.Duration) *http.Client {
	transport := http.DefaultTransport.(*http.Transport).Clone()
	if proxy != "" {
		if u, err := url.Parse(proxy); err == nil {
			transport.Proxy = http.ProxyURL(u)
		}
	}
	return &http.Client{Timeout: timeout, Transport: transport}
}

// githubHTTPClient 返回访问 GitHub 用的 HTTP 客户端；配置了代理时请求全部走代理。
func (a *App) githubHTTPClient(timeout time.Duration) *http.Client {
	a.settingsMu.Lock()
	proxy := strings.TrimSpace(a.settings.GitHubProxy)
	a.settingsMu.Unlock()
	return newGitHubHTTPClient(proxy, timeout)
}

// githubProbeURL 是连通性测试用的轻量接口，只取 1 条发布信息。
const githubProbeURL = "https://api.github.com/repos/magicindex/LiteMind/releases?per_page=1"

// handleTestGitHubProxy 用指定代理（留空则直连）探测 GitHub 是否可达，供设置页显示连通状态。
func (a *App) handleTestGitHubProxy(w http.ResponseWriter, r *http.Request) {
	var req struct {
		GitHubProxy string `json:"githubProxy"`
	}
	if err := json.NewDecoder(io.LimitReader(r.Body, 1<<20)).Decode(&req); err != nil {
		writeJSON(w, http.StatusBadRequest, map[string]any{"error": "请求格式不正确"})
		return
	}
	proxy := strings.TrimSpace(req.GitHubProxy)
	if err := validateProxyURL(proxy); err != nil {
		writeJSON(w, http.StatusBadRequest, map[string]any{"error": err.Error()})
		return
	}
	ctx, cancel := context.WithTimeout(r.Context(), 15*time.Second)
	defer cancel()
	probeReq, err := http.NewRequestWithContext(ctx, http.MethodGet, githubProbeURL, nil)
	if err != nil {
		writeJSON(w, http.StatusInternalServerError, map[string]any{"ok": false, "error": err.Error()})
		return
	}
	probeReq.Header.Set("Accept", "application/vnd.github+json")
	probeReq.Header.Set("User-Agent", "LiteMind-Server/"+appVersion)
	start := time.Now()
	res, err := newGitHubHTTPClient(proxy, 15*time.Second).Do(probeReq)
	elapsed := time.Since(start).Milliseconds()
	if err != nil {
		writeJSON(w, http.StatusOK, map[string]any{
			"ok":        false,
			"latencyMs": elapsed,
			"viaProxy":  proxy != "",
			"error":     describeGitHubError(err, proxy != ""),
		})
		return
	}
	defer res.Body.Close()
	_, _ = io.Copy(io.Discard, io.LimitReader(res.Body, 4096))
	out := map[string]any{
		"ok":        res.StatusCode == http.StatusOK,
		"status":    res.StatusCode,
		"latencyMs": elapsed,
		"viaProxy":  proxy != "",
	}
	if res.StatusCode != http.StatusOK {
		out["error"] = fmt.Sprintf("GitHub 返回 HTTP %d", res.StatusCode)
	}
	writeJSON(w, http.StatusOK, out)
}

// handleVisionMatch 客户端本地找图失败时的兜底识别接口：
// 客户端把「搜索区灰度图（base64）+ 参考图（base64）+ 坐标信息」发来，服务端重算 ZNCC 匹配。
// 仅在设置开启 serverVision 时生效；返回命中坐标（全局）或 found=false。
func (a *App) handleVisionMatch(w http.ResponseWriter, r *http.Request) {
	a.settingsMu.Lock()
	enabled := a.settings.ServerVision
	a.settingsMu.Unlock()
	if !enabled {
		writeJSON(w, http.StatusOK, map[string]any{"found": false, "reason": "服务端识别未开启"})
		return
	}
	var req struct {
		AreaBase64   string `json:"areaBase64"`
		TemplateBase64 string `json:"templateBase64"`
		AreaW        int    `json:"areaW"`
		AreaH        int    `json:"areaH"`
		TemplateW    int    `json:"templateW"`
		TemplateH    int    `json:"templateH"`
		AreaLeft     int    `json:"areaLeft"`
		AreaTop      int    `json:"areaTop"`
		CenterX      int    `json:"centerX"`
		CenterY      int    `json:"centerY"`
		Radius       int    `json:"radius"`
	}
	// body 限制 4MB：搜索区灰度图 base64 最坏约 1.1MB，留余量；超限直接回退本地。
	if err := json.NewDecoder(io.LimitReader(r.Body, 4<<20)).Decode(&req); err != nil {
		writeJSON(w, http.StatusBadRequest, map[string]any{"found": false, "error": "请求格式不正确"})
		return
	}
	area, err := base64.StdEncoding.DecodeString(req.AreaBase64)
	if err != nil || req.AreaW <= 0 || req.AreaH <= 0 || len(area) < req.AreaW*req.AreaH {
		writeJSON(w, http.StatusOK, map[string]any{"found": false, "reason": "搜索区图无效"})
		return
	}
	template, err := base64.StdEncoding.DecodeString(req.TemplateBase64)
	if err != nil || req.TemplateW <= 0 || req.TemplateH <= 0 || len(template) < req.TemplateW*req.TemplateH {
		writeJSON(w, http.StatusOK, map[string]any{"found": false, "reason": "参考图无效"})
		return
	}
	start := time.Now()
	hit := matchRegion(template, req.TemplateW, req.TemplateH, area, req.AreaW, req.AreaH,
		req.AreaLeft, req.AreaTop, req.CenterX, req.CenterY, req.Radius)
	elapsed := time.Since(start).Milliseconds()
	entry := telemetryEntry{
		Kind:       "vision",
		Mode:       "match",
		Duration:   elapsed,
		AreaPixels: req.AreaW * req.AreaH,
		TemplateW:  req.TemplateW,
		TemplateH:  req.TemplateH,
		Client:     strings.Split(r.RemoteAddr, ":")[0],
	}
	if hit == nil {
		entry.Found = false
		entry.Reason = "未找到可靠候选"
		a.telemetry.record(entry)
		writeJSON(w, http.StatusOK, map[string]any{"found": false, "reason": "服务端未找到可靠候选"})
		return
	}
	entry.Found = true
	entry.Reason = "命中 score=" + formatScore(hit.Score)
	a.telemetry.record(entry)
	writeJSON(w, http.StatusOK, map[string]any{
		"found":       true,
		"x":           hit.X,
		"y":           hit.Y,
		"score":       hit.Score,
		"scale":       hit.Scale,
		"ambiguous":   hit.Ambiguous,
		"secondX":     hit.SecondX,
		"secondY":     hit.SecondY,
		"secondScore": hit.SecondScore,
	})
}

// currentProxy 返回当前生效的 GitHub 代理地址（可能为空）。
func (a *App) currentProxy() string {
	a.settingsMu.Lock()
	defer a.settingsMu.Unlock()
	return strings.TrimSpace(a.settings.GitHubProxy)
}

// handleOcrLocate 客户端文字识别接口：
// mode=locate：返回目标文字框中心坐标（供 locate_text / click textTarget 用）；
// mode=exists：判断目标词是否存在于搜索区（供 if_text 用）。
// 仅在设置开启 serverOcr 时生效；引擎缺失或未命中时返回明确 found=false/坐标为空。
func (a *App) handleOcrLocate(w http.ResponseWriter, r *http.Request) {
	a.settingsMu.Lock()
	enabled := a.settings.ServerOcr
	a.settingsMu.Unlock()
	if !enabled {
		writeJSON(w, http.StatusOK, map[string]any{"found": false, "reason": "服务端文字识别未开启"})
		return
	}
	if !ocrAvailable() {
		writeJSON(w, http.StatusOK, map[string]any{"found": false, "reason": "tesseract 引擎未安装", "engine": false})
		return
	}
	var req struct {
		AreaBase64 string `json:"areaBase64"`
		Target     string `json:"target"`
		Mode       string `json:"mode"` // locate | exists
		AreaW      int    `json:"areaW"`
		AreaH      int    `json:"areaH"`
		AreaLeft   int    `json:"areaLeft"`
		AreaTop    int    `json:"areaTop"`
	}
	if err := json.NewDecoder(io.LimitReader(r.Body, 4<<20)).Decode(&req); err != nil {
		writeJSON(w, http.StatusBadRequest, map[string]any{"found": false, "error": "请求格式不正确"})
		return
	}
	if strings.TrimSpace(req.Target) == "" {
		writeJSON(w, http.StatusOK, map[string]any{"found": false, "reason": "未提供目标文字"})
		return
	}
	area, err := base64.StdEncoding.DecodeString(req.AreaBase64)
	if err != nil || req.AreaW <= 0 || req.AreaH <= 0 || len(area) < req.AreaW*req.AreaH {
		writeJSON(w, http.StatusOK, map[string]any{"found": false, "reason": "搜索区图无效"})
		return
	}
	mode := req.Mode
	if mode == "" {
		mode = "locate"
	}
	start := time.Now()
	hit, err := recognizeText(area, req.AreaW, req.AreaH, req.Target, req.AreaLeft, req.AreaTop, mode)
	elapsed := time.Since(start).Milliseconds()
	entry := telemetryEntry{
		Kind:       "ocr",
		Mode:       mode,
		Duration:   elapsed,
		AreaPixels: req.AreaW * req.AreaH,
		Target:     req.Target,
		Client:     strings.Split(r.RemoteAddr, ":")[0],
	}
	if err != nil {
		entry.Found = false
		entry.Reason = "OCR 调用失败"
		a.telemetry.record(entry)
		writeJSON(w, http.StatusOK, map[string]any{"found": false, "reason": "OCR 调用失败：" + err.Error()})
		return
	}
	if hit == nil {
		entry.Found = false
		entry.Reason = "未识别到文字"
		a.telemetry.record(entry)
		writeJSON(w, http.StatusOK, map[string]any{"found": false, "reason": "未识别到文字"})
		return
	}
	// exists 模式：判断是否命中（Conf>0 即目标词存在）。
	if mode == "exists" {
		found := hit.Conf > 0
		entry.Found = found
		if found {
			entry.Reason = "目标词存在"
		} else {
			entry.Reason = "目标词不存在"
		}
		a.telemetry.record(entry)
		writeJSON(w, http.StatusOK, map[string]any{"found": found, "allText": hit.AllText})
		return
	}
	// locate 模式：Conf==0 表示未匹配到目标词。
	if hit.Conf <= 0 {
		entry.Found = false
		entry.Reason = "未匹配到目标文字"
		a.telemetry.record(entry)
		writeJSON(w, http.StatusOK, map[string]any{"found": false, "reason": "未匹配到目标文字", "allText": hit.AllText})
		return
	}
	entry.Found = true
	entry.Reason = "命中「" + hit.Text + "」"
	a.telemetry.record(entry)
	writeJSON(w, http.StatusOK, map[string]any{
		"found":   true,
		"x":       hit.X,
		"y":       hit.Y,
		"w":       hit.W,
		"h":       hit.H,
		"conf":    hit.Conf,
		"text":    hit.Text,
		"allText": hit.AllText,
	})
}

// handleTelemetry 返回服务器识别实时统计与最近调用记录，供高级页面面板展示。
func (a *App) handleTelemetry(w http.ResponseWriter, r *http.Request) {
	stats, entries := a.telemetry.snapshot()
	writeJSON(w, http.StatusOK, map[string]any{
		"stats":   stats,
		"entries": entries,
	})
}

// handleSchedulingLoad 多终端协同调度面板：返回每台客户端的负载（busy 任务数 / 并发上限 / 在线状态）。
func (a *App) handleSchedulingLoad(w http.ResponseWriter, r *http.Request) {
	a.store.mu.Lock()
	defer a.store.mu.Unlock()

	now := time.Now()
	busyCutoff := now.Add(-45 * time.Second)
	busyCount := make(map[string]int)
	for _, as := range a.store.state.Assignments {
		switch as.Status {
		case "accepted", "running", "waiting_review":
		default:
			continue
		}
		if as.UpdatedAt.Before(busyCutoff) {
			continue
		}
		busyCount[as.ClientID]++
	}

	maxConcurrent := a.settings.MaxConcurrentPerClient
	if maxConcurrent <= 0 {
		maxConcurrent = 1
	}

	type clientLoad struct {
		ClientID      string `json:"clientId"`
		ClientName    string `json:"clientName"`
		Online        bool   `json:"online"`
		BusyTasks     int    `json:"busyTasks"`
		MaxConcurrent int    `json:"maxConcurrent"`
		Capacity      string `json:"capacity"` // 闲置 / 运行中 / 满载
	}
	var loads []clientLoad
	for _, c := range a.store.state.Clients {
		online := now.Sub(c.LastSeen) < 90*time.Second
		busy := busyCount[c.ID]
		capacity := "闲置"
		if busy >= maxConcurrent {
			capacity = "满载"
		} else if busy > 0 {
			capacity = "运行中"
		}
		name := c.Name
		if name == "" {
			name = c.Hostname
		}
		loads = append(loads, clientLoad{
			ClientID:      c.ID,
			ClientName:    name,
			Online:        online,
			BusyTasks:     busy,
			MaxConcurrent: maxConcurrent,
			Capacity:      capacity,
		})
	}

	writeJSON(w, http.StatusOK, map[string]any{
		"maxConcurrentPerClient": maxConcurrent,
		"clients":               loads,
	})
}

// maskProxy 隐藏代理地址里的账号密码，用于展示在错误提示中。
func maskProxy(proxy string) string {
	if proxy == "" {
		return ""
	}
	u, err := url.Parse(proxy)
	if err != nil || u.Host == "" {
		return proxy
	}
	return u.Scheme + "://" + u.Host
}

// githubNetworkError 生成便于排错的连接错误文案，注明本次是直连还是经代理。
func githubNetworkError(action string, err error, proxy string) error {
	if proxy == "" {
		return fmt.Errorf("%s失败：无法连接 GitHub（直连，可在设置中配置代理）：%w", action, err)
	}
	return fmt.Errorf("%s失败：无法连接 GitHub（经代理 %s）：%w", action, maskProxy(proxy), err)
}

// describeGitHubError 把网络错误翻译成设置页能读懂的原因。
func describeGitHubError(err error, viaProxy bool) string {
	msg := err.Error()
	lower := strings.ToLower(msg)
	switch {
	case strings.Contains(lower, "proxyconnect") || strings.Contains(lower, "socks"):
		return "代理连接失败：" + msg
	case strings.Contains(lower, "timeout") || strings.Contains(lower, "deadline exceeded"):
		return "请求超时：" + msg
	}
	if viaProxy {
		return "经代理访问 GitHub 失败：" + msg
	}
	return "无法连接 GitHub：" + msg
}

func (a *App) handleGetSettings(w http.ResponseWriter, r *http.Request) {
	a.settingsMu.Lock()
	proxy := a.settings.GitHubProxy
	vision := a.settings.ServerVision
	ocr := a.settings.ServerOcr
	maxConcurrent := a.settings.MaxConcurrentPerClient
	a.settingsMu.Unlock()
	writeJSON(w, http.StatusOK, map[string]any{"githubProxy": proxy, "serverVision": vision, "serverOcr": ocr, "ocrAvailable": ocrAvailable(), "maxConcurrentPerClient": maxConcurrent})
}

func (a *App) handleUpdateSettings(w http.ResponseWriter, r *http.Request) {
	var req struct {
		GitHubProxy            string `json:"githubProxy"`
		ServerVision           *bool  `json:"serverVision"`
		ServerOcr              *bool  `json:"serverOcr"`
		MaxConcurrentPerClient *int   `json:"maxConcurrentPerClient"`
	}
	if err := json.NewDecoder(io.LimitReader(r.Body, 1<<20)).Decode(&req); err != nil {
		writeJSON(w, http.StatusBadRequest, map[string]any{"error": "请求格式不正确"})
		return
	}
	proxy := strings.TrimSpace(req.GitHubProxy)
	if err := validateProxyURL(proxy); err != nil {
		writeJSON(w, http.StatusBadRequest, map[string]any{"error": err.Error()})
		return
	}
	a.settingsMu.Lock()
	a.settings.GitHubProxy = proxy
	if req.ServerVision != nil {
		a.settings.ServerVision = *req.ServerVision
	}
	if req.ServerOcr != nil {
		a.settings.ServerOcr = *req.ServerOcr
	}
	if req.MaxConcurrentPerClient != nil {
		mc := *req.MaxConcurrentPerClient
		if mc < 1 {
			mc = 1
		}
		if mc > 4 {
			mc = 4
		}
		a.settings.MaxConcurrentPerClient = mc
	}
	vision := a.settings.ServerVision
	ocr := a.settings.ServerOcr
	maxConcurrent := a.settings.MaxConcurrentPerClient
	a.settingsMu.Unlock()
	if err := a.saveServerSettings(); err != nil {
		writeJSON(w, http.StatusInternalServerError, map[string]any{"error": "保存设置失败：" + err.Error()})
		return
	}
	// 代理可能刚被修改：立即用新配置重新检测一次版本。
	go a.checkUpdates()
	writeJSON(w, http.StatusOK, map[string]any{"ok": true, "githubProxy": proxy, "serverVision": vision, "serverOcr": ocr, "maxConcurrentPerClient": maxConcurrent})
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

// restoreClientPresence 从历史日志恢复上下线状态，服务重启不会重复记录同一段离线或在线。
func (a *App) restoreClientPresence() {
	if a.logs == nil {
		return
	}
	a.presenceMu.Lock()
	defer a.presenceMu.Unlock()
	if a.offlineNotified == nil {
		a.offlineNotified = make(map[string]bool)
	}
	for id, offline := range a.logs.clientPresenceStates() {
		a.offlineNotified[id] = offline
	}
}

// onClientOnline 只在首次接入或离线恢复时记录上线；map 中 false 表示已知在线。
func (a *App) onClientOnline(c *Client) {
	if c == nil {
		return
	}
	a.presenceMu.Lock()
	defer a.presenceMu.Unlock()
	if a.offlineNotified == nil {
		a.offlineNotified = make(map[string]bool)
	}
	offline, known := a.offlineNotified[c.ID]
	if known && !offline {
		return
	}
	a.offlineNotified[c.ID] = false
	a.logClientEvent("info", c, fmt.Sprintf("客户端上线（IP %s，版本 %s）", c.LastIP, fallback(c.Version, "-")))
}

// runPresenceSweeper 定期检测长时间无心跳的客户端并记录离线日志，
// 同时自动清理超过 7 天不上线的终端连接记录（连同其 pending assignments）。
func (a *App) runPresenceSweeper() {
	ticker := time.NewTicker(60 * time.Second)
	defer ticker.Stop()
	for range ticker.C {
		a.checkOfflineClients()
		a.cleanupStaleClients()
	}
}

const clientRetentionDays = 7 // 超过此天数不上线就删 client 记录

func (a *App) cleanupStaleClients() {
	now := time.Now()
	cutoff := now.AddDate(0, 0, -clientRetentionDays)
	stale := a.store.purgeStaleClients(cutoff)
	if stale == 0 {
		return
	}
	log.Printf("自动清理 %d 个超过 %d 天不上线的终端连接记录", stale, clientRetentionDays)
}

// purgeStaleClients 从 state 中删除 LastSeen < cutoff 的 client，
// 同时清理指向这些 client 的 pending assignments。返回删除数量。
func (s *Store) purgeStaleClients(cutoff time.Time) int {
	s.mu.Lock()
	defer s.mu.Unlock()

	var keptClients []*Client
	var removedIDs []string
	for _, c := range s.state.Clients {
		if !c.LastSeen.IsZero() && c.LastSeen.Before(cutoff) {
			removedIDs = append(removedIDs, c.ID)
			continue
		}
		keptClients = append(keptClients, c)
	}
	if len(removedIDs) == 0 {
		return 0
	}
	s.state.Clients = keptClients

	// 清理指向被删 client 的 pending assignments
	removedSet := make(map[string]bool, len(removedIDs))
	for _, id := range removedIDs {
		removedSet[id] = true
	}
	var keptAssigns []*Assignment
	for _, asn := range s.state.Assignments {
		if removedSet[asn.ClientID] && asn.Status == "pending" {
			continue
		}
		keptAssigns = append(keptAssigns, asn)
	}
	s.state.Assignments = keptAssigns

	_ = s.saveLocked()
	return len(removedIDs)
}

func (a *App) checkOfflineClients() {
	now := time.Now()
	for _, c := range a.store.clients() {
		if now.Sub(c.LastSeen) <= 120*time.Second {
			continue
		}
		a.presenceMu.Lock()
		offline, known := a.offlineNotified[c.ID]
		if known && offline {
			a.presenceMu.Unlock()
			continue
		}
		a.offlineNotified[c.ID] = true
		a.logClientEvent("warn", &Client{ID: c.ID, Name: c.Name, LastIP: c.LastIP}, "客户端离线（超过 120 秒无心跳）")
		a.presenceMu.Unlock()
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
	settings, settingsPath := loadServerSettings(dataDir)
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
		settingsPath:    settingsPath,
		settings:        settings,
		offlineNotified: make(map[string]bool),
		telemetry:       newTelemetry(),
	}
	app.restoreClientPresence()
	go executions.runRetentionCleaner()
	go executions.runStaleSweeper(func() map[string]bool {
		return app.store.offlineClientIDs(time.Now())
	})
	go logs.runRetentionCleaner()
	go app.runPresenceSweeper()
	go app.runUpdateChecker()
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
	mux.HandleFunc("GET /api/settings", app.authAPI(app.handleGetSettings))
	mux.HandleFunc("POST /api/settings", app.authAdmin(app.handleUpdateSettings))
	mux.HandleFunc("POST /api/settings/proxy-test", app.authAPI(app.handleTestGitHubProxy))
	mux.HandleFunc("GET /api/update-check", app.authAPI(app.handleUpdateCheck))
	mux.HandleFunc("POST /api/update-check", app.authAdmin(app.handleRefreshUpdateCheck))
	mux.HandleFunc("GET /icon.png", app.handleIcon)
	mux.HandleFunc("GET /download/client", app.authAPI(app.handleClientDownload))
	mux.HandleFunc("GET /api/client-packages", app.authAPI(app.handleListClientPackages))
	mux.HandleFunc("POST /api/client-packages/pull", app.authAdmin(app.handlePullClientPackage))
	mux.HandleFunc("GET /api/client-packages/{name}/download", app.authAPI(app.handleDownloadClientPackage))
	mux.HandleFunc("DELETE /api/client-packages/{name}", app.authAdmin(app.handleDeleteClientPackage))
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
	mux.HandleFunc("POST /api/client/executions/{id}/status", app.authClient(app.handleClientUpdateExecutionStatus))
	mux.HandleFunc("POST /api/client/executions/{id}/finish", app.authClient(app.handleClientFinishExecution))
	mux.HandleFunc("POST /api/client/vision-match", app.authClient(app.handleVisionMatch))
	mux.HandleFunc("POST /api/client/ocr-locate", app.authClient(app.handleOcrLocate))
	mux.HandleFunc("GET /api/telemetry", app.authAPI(app.handleTelemetry))
	mux.HandleFunc("GET /api/executions/incidents", app.authAPI(app.handleIncidents))
	mux.HandleFunc("GET /api/scheduling/load", app.authAPI(app.handleSchedulingLoad))
	mux.HandleFunc("GET /api/clients", app.authAPI(app.handleClients))
	mux.HandleFunc("GET /api/stats", app.authAPI(app.handleStats))
	mux.HandleFunc("GET /api/projects", app.authAPI(app.handleListProjects))
	mux.HandleFunc("POST /api/projects", app.authAPI(app.handleCreateProject))
	mux.HandleFunc("GET /api/projects/{id}", app.authAPI(app.handleGetProject))
	mux.HandleFunc("PUT /api/projects/{id}", app.authAPI(app.handleUpdateProject))
	mux.HandleFunc("DELETE /api/projects/{id}", app.authAPI(app.handleDeleteProject))
	mux.HandleFunc("POST /api/projects/{id}/send", app.authAPI(app.handleSendProject))
	mux.HandleFunc("POST /api/assignments/{id}/stop", app.authAPI(app.handleStopAssignment))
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

	// 监听地址：显式使用 tcp4 协议栈，只绑定 IPv4，绝不监听 IPv6，
	// 避免服务直接暴露到公网 IPv6。局域网 IPv4 客户端仍可正常连接。
	// 如需收紧到本机回环，用户可设置 LITEMIND_BIND=127.0.0.1；
	// 如需绑定指定网卡，设为具体 IPv4 地址（如 192.168.3.201）。
	bindAddr := strings.TrimSpace(os.Getenv("LITEMIND_BIND"))
	if bindAddr == "" {
		bindAddr = "0.0.0.0"
	}
	listenAddr := net.JoinHostPort(bindAddr, port)
	ln, err := net.Listen("tcp4", listenAddr)
	if err != nil {
		log.Fatalf("HTTP 监听失败（tcp4 %s）: %v", listenAddr, err)
	}
	srv := &http.Server{
		Handler:           withLogging(mux),
		ReadHeaderTimeout: 10 * time.Second,
		// 写超时兜底：个别接口（用户管理）在持锁期间写响应，慢客户端/半开连接
		// 若永久不读会把锁一直占住；超时后连接被断开，锁随之释放。
		WriteTimeout: 30 * time.Second,
		IdleTimeout:  120 * time.Second,
	}
	log.Printf("HTTP 监听 tcp4 %s（由 LITEMIND_BIND 控制，仅 IPv4，不监听 IPv6）", listenAddr)
	log.Fatal(srv.Serve(ln))
}
