package main

import (
	"encoding/json"
	"fmt"
	"io"
	"net/http"
	"strings"
	"time"
)

const (
	// updateCheckInterval 版本检测周期：GitHub 发布不频繁，30 分钟足以发现新版本，又不至于频繁请求。
	updateCheckInterval = 30 * time.Minute
	// updateCheckInitialDelay 启动后稍等再检测，避开启动时的数据加载。
	updateCheckInitialDelay = 20 * time.Second
	// releasesPageURL 是提示中的发布页地址（没有具体版本地址时使用）。
	releasesPageURL = "https://github.com/magicindex/LiteMind/releases"
)

// versionUpdate 单个组件的版本检测结果：current 是本机版本，latest 是 GitHub 上的最新版本。
type versionUpdate struct {
	Current   string `json:"current,omitempty"`
	Latest    string `json:"latest,omitempty"`
	HasUpdate bool   `json:"hasUpdate"`
	URL       string `json:"url,omitempty"`
	Name      string `json:"name,omitempty"`
}

// updateCheckStatus 是一次版本检测的完整结果，缓存在内存里供网页端随时读取。
type updateCheckStatus struct {
	CheckedAt time.Time     `json:"checkedAt"`
	Source    string        `json:"source"`
	Error     string        `json:"error,omitempty"`
	Server    versionUpdate `json:"server"`
	Client    versionUpdate `json:"client"`
}

// updateReport 在检测结果上补充终端统计，供网页端提示哪些终端还在用旧客户端。
type updateReport struct {
	updateCheckStatus
	OutdatedClients int `json:"outdatedClients"`
	TotalClients    int `json:"totalClients"`
}

// releaseMeta 是 GitHub 发布信息中检测版本需要的字段。
type releaseMeta struct {
	Tag    string
	URL    string
	Assets []clientReleaseAsset
}

// normalizeVersion 去掉版本号可能带的 v 前缀（如 v0.1.16 → 0.1.16）。
func normalizeVersion(raw string) string {
	value := strings.TrimSpace(raw)
	value = strings.TrimPrefix(value, "v")
	value = strings.TrimPrefix(value, "V")
	return value
}

// isVersionLike 判断字符串是否只由数字和点组成，避免把说明性 tag 当成版本号比较。
func isVersionLike(value string) bool {
	if value == "" {
		return false
	}
	hasDigit := false
	for _, r := range value {
		switch {
		case r >= '0' && r <= '9':
			hasDigit = true
		case r == '.':
		default:
			return false
		}
	}
	return hasDigit
}

// fetchReleases 读取 GitHub 发布列表（已过滤草稿与预发布），代理设置与服务端拉取客户端安装包一致。
func (a *App) fetchReleases() ([]releaseMeta, error) {
	releaseURL := a.clientReleaseURL
	if releaseURL == "" {
		releaseURL = clientReleasesAPI
	}
	req, err := http.NewRequest(http.MethodGet, releaseURL, nil)
	if err != nil {
		return nil, err
	}
	req.Header.Set("Accept", "application/vnd.github+json")
	req.Header.Set("User-Agent", "LiteMind-Server/"+appVersion)
	proxy := a.currentProxy()
	client := newGitHubHTTPClient(proxy, 30*time.Second)
	var res *http.Response
	for attempt := 1; ; attempt++ {
		res, err = client.Do(req)
		if err == nil {
			break
		}
		if attempt >= 2 {
			return nil, githubNetworkError("检测新版本", err, proxy)
		}
		time.Sleep(time.Duration(attempt) * time.Second)
	}
	defer res.Body.Close()
	if res.StatusCode != http.StatusOK {
		return nil, fmt.Errorf("GitHub 查询返回 HTTP %d", res.StatusCode)
	}
	var payload []struct {
		TagName    string               `json:"tag_name"`
		HTMLURL    string               `json:"html_url"`
		Draft      bool                 `json:"draft"`
		Prerelease bool                 `json:"prerelease"`
		Assets     []clientReleaseAsset `json:"assets"`
	}
	if err := json.NewDecoder(io.LimitReader(res.Body, 8<<20)).Decode(&payload); err != nil {
		return nil, fmt.Errorf("解析 GitHub 发布信息失败：%w", err)
	}
	releases := make([]releaseMeta, 0, len(payload))
	for _, release := range payload {
		if release.Draft || release.Prerelease {
			continue
		}
		releases = append(releases, releaseMeta{Tag: release.TagName, URL: release.HTMLURL, Assets: release.Assets})
	}
	return releases, nil
}

// latestLocalClientVersion 返回服务器本地客户端安装包中的最高版本。
func (a *App) latestLocalClientVersion() string {
	latest := ""
	for _, item := range a.clientPackages() {
		if compareClientPackageVersions(item.Version, latest) > 0 {
			latest = item.Version
		}
	}
	return latest
}

// checkUpdates 检测服务端与客户端是否有新版本：服务端比较 GitHub 最新 tag，
// 客户端比较 GitHub 最新资产与服务器本地安装包版本。网络异常时保留上次结果，只记录错误。
func (a *App) checkUpdates() updateCheckStatus {
	status := updateCheckStatus{CheckedAt: time.Now(), Source: "github"}
	status.Server.Current = appVersion
	status.Client.Current = a.latestLocalClientVersion()

	releases, err := a.fetchReleases()
	if err != nil {
		previous := a.currentUpdateStatus()
		status.Server = previous.Server
		status.Server.Current = appVersion
		status.Client = previous.Client
		status.Client.Current = a.latestLocalClientVersion()
		status.Client.HasUpdate = compareClientPackageVersions(status.Client.Latest, status.Client.Current) > 0
		status.Source = "error"
		status.Error = err.Error()
		a.storeUpdateStatus(status)
		return status
	}

	for _, release := range releases {
		if version := normalizeVersion(release.Tag); isVersionLike(version) &&
			compareClientPackageVersions(version, status.Server.Latest) > 0 {
			status.Server.Latest = version
			status.Server.URL = fallback(release.URL, releasesPageURL)
		}
		for _, asset := range release.Assets {
			_, _, version, ok := parseClientPackageName(asset.Name)
			if !ok {
				continue
			}
			if compareClientPackageVersions(version, status.Client.Latest) > 0 {
				status.Client.Latest = version
				status.Client.Name = asset.Name
				status.Client.URL = fallback(release.URL, releasesPageURL)
			}
		}
	}
	if status.Server.URL == "" {
		status.Server.URL = releasesPageURL
	}
	if status.Client.URL == "" {
		status.Client.URL = releasesPageURL
	}
	status.Server.HasUpdate = compareClientPackageVersions(status.Server.Latest, status.Server.Current) > 0
	status.Client.HasUpdate = compareClientPackageVersions(status.Client.Latest, status.Client.Current) > 0
	a.storeUpdateStatus(status)
	return status
}

// storeUpdateStatus 保存检测结果，并在首次发现新版本时写入系统日志提醒管理员。
func (a *App) storeUpdateStatus(status updateCheckStatus) {
	a.updateMu.Lock()
	a.updateCheck = status
	notifyServer := status.Server.HasUpdate && status.Server.Latest != "" && a.notifiedServer != status.Server.Latest
	notifyClient := status.Client.HasUpdate && status.Client.Latest != "" && a.notifiedClient != status.Client.Latest
	if notifyServer {
		a.notifiedServer = status.Server.Latest
	}
	if notifyClient {
		a.notifiedClient = status.Client.Latest
	}
	a.updateMu.Unlock()

	if notifyServer {
		a.logSystem("warn", fmt.Sprintf("检测到服务端新版本 v%s（当前 v%s），请前往 %s 更新",
			status.Server.Latest, appVersion, fallback(status.Server.URL, releasesPageURL)))
	}
	if notifyClient {
		a.logSystem("warn", fmt.Sprintf("检测到客户端新版本 v%s（服务器安装包 %s），可在客户端页面点「从 GitHub 拉取最新版」",
			status.Client.Latest, fallback(status.Client.Current, "未提供")))
	}
}

func (a *App) currentUpdateStatus() updateCheckStatus {
	a.updateMu.Lock()
	defer a.updateMu.Unlock()
	return a.updateCheck
}

// updateReport 汇总检测结果与终端版本分布：统计有多少终端不是最新客户端。
func (a *App) updateReport() updateReport {
	status := a.currentUpdateStatus()
	clients := a.store.clients()
	outdated := 0
	for _, c := range clients {
		if c.Version == "" || status.Client.Latest == "" {
			continue
		}
		if compareClientPackageVersions(status.Client.Latest, c.Version) > 0 {
			outdated++
		}
	}
	return updateReport{updateCheckStatus: status, OutdatedClients: outdated, TotalClients: len(clients)}
}

// runUpdateChecker 定时检测新版本，发现服务端或客户端更新时记日志，网页端随后弹出提示。
// 启动后的首次检测会写一条汇总日志，方便管理员确认检测是否正常。
func (a *App) runUpdateChecker() {
	time.Sleep(updateCheckInitialDelay)
	first := true
	for {
		status := a.checkUpdates()
		if first {
			first = false
			a.logUpdateSummary(status)
		}
		time.Sleep(updateCheckInterval)
	}
}

// logUpdateSummary 把首次检测结果写入系统日志：失败记警告，成功记一行版本概况。
func (a *App) logUpdateSummary(status updateCheckStatus) {
	if status.Error != "" {
		a.logSystem("warn", "版本检测失败："+status.Error)
		return
	}
	server := "已是最新 v" + appVersion
	if status.Server.HasUpdate {
		server = fmt.Sprintf("可更新到 v%s（当前 v%s）", status.Server.Latest, appVersion)
	}
	client := "未获取到发布资产"
	if status.Client.Latest != "" {
		client = "最新 v" + status.Client.Latest
		if status.Client.HasUpdate {
			client += fmt.Sprintf("（服务器安装包 %s）", fallback(status.Client.Current, "未提供"))
		}
	}
	a.logSystem("info", fmt.Sprintf("版本检测完成：服务端 %s，客户端 %s", server, client))
}

func (a *App) handleUpdateCheck(w http.ResponseWriter, r *http.Request) {
	writeJSON(w, http.StatusOK, a.updateReport())
}

// handleRefreshUpdateCheck 立即重新检测一次版本（管理员手动触发）。
func (a *App) handleRefreshUpdateCheck(w http.ResponseWriter, r *http.Request) {
	a.checkUpdates()
	writeJSON(w, http.StatusOK, a.updateReport())
}
