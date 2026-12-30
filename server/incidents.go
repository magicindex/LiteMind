package main

import (
	"strings"
	"time"
)

// 异常分析与恢复：从执行记录中聚合失败（failed）的执行，
// 按错误模式分类，给出人工复核要点与恢复建议，供高级页面板展示。

// incidentEntry 单条失败执行的分析结果。
type incidentEntry struct {
	ExecutionID   string    `json:"executionId"`
	ProjectName   string    `json:"projectName"`
	ClientName    string    `json:"clientName"`
	FinishedAt    time.Time `json:"finishedAt"`
	Error         string    `json:"error"`
	CurrentCard   int       `json:"currentCard"`
	ErrorCategory string    `json:"errorCategory"` // 错误分类
	Advice        string    `json:"advice"`        // 恢复建议
}

// incidentSummary 汇总统计。
type incidentSummary struct {
	TotalFailed int `json:"totalFailed"` // 最近30天失败总数
	InVision     int `json:"inVision"`    // 找图/视觉相关失败
	InOcr        int `json:"inOcr"`       // 文字识别相关失败
	InEnv        int `json:"inEnv"`       // 环境/窗口相关失败
	InNetwork    int `json:"inNetwork"`   // 网络/服务端不可达
	InOther      int `json:"inOther"`     // 其它
}

// classifyError 按错误信息与当前命令把失败归类，并给出恢复建议。
func classifyError(errMsg, currentCmd string) (category, advice string) {
	e := strings.ToLower(errMsg + " " + currentCmd)
	switch {
	case strings.Contains(e, "找图") || strings.Contains(e, "未找到") || strings.Contains(e, "视觉") || strings.Contains(e, "vision") || strings.Contains(e, "匹配"):
		return "找图/视觉", "目标界面可能未出现或发生变化：检查目标窗口是否已打开、页面是否跳转到预期位置；可开启「服务端视觉识别」兜底，或重新录制该找图卡片的参考图。"
	case strings.Contains(e, "文字") || strings.Contains(e, "ocr") || strings.Contains(e, "识别"):
		return "文字识别", "文字未识别到：确认目标文字在屏幕上可见、清晰；检查服务端是否安装 tesseract-ocr 与 chi_sim 中文包；必要时开启「服务端文字识别」。"
	case strings.Contains(e, "分辨率") || strings.Contains(e, "缩放") || strings.Contains(e, "窗口") || strings.Contains(e, "环境") || strings.Contains(e, "屏幕"):
		return "环境/窗口", "当前环境与录制基线不一致：把客户端分辨率与 DPI 缩放调整到录制时的设置，或重新在当前环境录制该项目。"
	case strings.Contains(e, "网络") || strings.Contains(e, "连接") || strings.Contains(e, "超时") || strings.Contains(e, "unreachable") || strings.Contains(e, "timeout"):
		return "网络/服务端", "服务端不可达或超时：检查客户端到服务端的网络连通性、服务端是否在线；网络恢复后可直接续执行。"
	default:
		if strings.TrimSpace(errMsg) == "" {
			return "未知", "执行以失败结束但无具体错误信息：查看执行日志定位失败卡片，确认该卡片操作是否被人工中断或目标状态异常。"
		}
		return "其它", "查看执行日志中失败卡片的上下文：确认目标应用状态、是否有弹窗拦截；排除后可从失败卡片续执行。"
	}
}

// analyzeIncidents 从执行 store 聚合最近的失败执行，分类并给出建议。
func (a *App) analyzeIncidents(limit int) (incidentSummary, []incidentEntry) {
	summary := incidentSummary{}
	var entries []incidentEntry

	// 拉取最近的执行记录（含失败的）
	list, _ := a.executions.list(executionListFilter{Status: "failed"}, 1, limit)
	for _, e := range list {
		category, advice := classifyError(e.Error, e.CurrentCommand)
		entry := incidentEntry{
			ExecutionID:   e.ID,
			ProjectName:   e.ProjectName,
			ClientName:    e.ClientName,
			Error:         e.Error,
			CurrentCard:   e.CurrentCard,
			ErrorCategory: category,
			Advice:        advice,
		}
		if e.FinishedAt != nil {
			entry.FinishedAt = *e.FinishedAt
		}
		entries = append(entries, entry)
		summary.TotalFailed++
		switch category {
		case "找图/视觉":
			summary.InVision++
		case "文字识别":
			summary.InOcr++
		case "环境/窗口":
			summary.InEnv++
		case "网络/服务端":
			summary.InNetwork++
		default:
			summary.InOther++
		}
	}
	return summary, entries
}
