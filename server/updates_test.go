package main

import (
	"io"
	"net/http"
	"net/http/httptest"
	"testing"
)

// TestCheckUpdatesDetectsNewServerAndClient 覆盖版本检测的核心逻辑：
// 服务端比较最新 tag，客户端比较 GitHub 最新资产，草稿版本不参与比较。
func TestCheckUpdatesDetectsNewServerAndClient(t *testing.T) {
	const payload = `[
		{"tag_name":"v0.1.17","html_url":"https://example.com/releases/v0.1.17","assets":[
			{"name":"cyberzero.litemind-0.1.17.fpk","size":10,"browser_download_url":"https://example.com/a.fpk"},
			{"name":"LiteMind.Client-2026.12.12.60-win-x64.exe","size":10,"browser_download_url":"https://example.com/b.exe"}]},
		{"tag_name":"v0.1.15","html_url":"https://example.com/releases/v0.1.15","assets":[
			{"name":"LiteMind.Client-2026.12.12.52-win-x64.exe","size":10,"browser_download_url":"https://example.com/c.exe"}]},
		{"tag_name":"v0.9.9","draft":true,"html_url":"https://example.com/draft","assets":[]}
	]`
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		w.Header().Set("Content-Type", "application/json")
		_, _ = io.WriteString(w, payload)
	}))
	defer server.Close()

	app := &App{clientReleaseURL: server.URL}
	status := app.checkUpdates()

	if status.Source != "github" || status.Error != "" {
		t.Fatalf("检测结果异常：source=%q error=%q", status.Source, status.Error)
	}
	if status.Server.Latest != "0.1.17" || !status.Server.HasUpdate {
		t.Fatalf("服务端新版本检测不正确：%+v", status.Server)
	}
	if status.Client.Latest != "2026.12.12.60" || !status.Client.HasUpdate {
		t.Fatalf("客户端新版本检测不正确：%+v", status.Client)
	}
	if status.Client.Name != "LiteMind.Client-2026.12.12.60-win-x64.exe" {
		t.Fatalf("客户端最新资产不正确：%q", status.Client.Name)
	}
	if got := app.currentUpdateStatus(); got.Server.Latest != "0.1.17" {
		t.Fatalf("检测结果未缓存：%+v", got.Server)
	}
}

// TestCheckUpdatesKeepsPreviousResultOnError 保证网络异常时保留上次的检测结果，提示不会忽有忽无。
func TestCheckUpdatesKeepsPreviousResultOnError(t *testing.T) {
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		w.WriteHeader(http.StatusInternalServerError)
	}))
	defer server.Close()

	app := &App{clientReleaseURL: server.URL}
	app.updateCheck = updateCheckStatus{
		Server: versionUpdate{Current: appVersion, Latest: "0.1.17", HasUpdate: true},
		Client: versionUpdate{Latest: "2026.12.12.60", HasUpdate: true},
	}
	status := app.checkUpdates()

	if status.Source != "error" || status.Error == "" {
		t.Fatalf("异常检测未标记失败：%+v", status)
	}
	if status.Server.Latest != "0.1.17" || !status.Server.HasUpdate {
		t.Fatalf("服务端上次结果未保留：%+v", status.Server)
	}
	if status.Client.Latest != "2026.12.12.60" {
		t.Fatalf("客户端上次结果未保留：%+v", status.Client)
	}
}
