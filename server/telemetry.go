package main

import (
	"fmt"
	"sync"
	"time"
)

// 服务器识别实时统计：记录每次视觉/文字识别调用的耗时、命中情况、输入规模，
// 供「高级」页面实时面板展示服务器到底参与了多少次计算、每次花多久、命中率多少。

// telemetryEntry 单次识别调用的快照。
type telemetryEntry struct {
	Kind      string    `json:"kind"`      // vision | ocr
	Mode      string    `json:"mode"`      // vision 固定 match；ocr 为 locate/exists
	At        time.Time `json:"at"`        // 调用时间
	Duration  int64     `json:"durationMs"` // 服务端计算耗时（毫秒）
	Found     bool      `json:"found"`     // 是否命中
	Reason    string    `json:"reason"`    // 未命中原因或命中补充
	AreaPixels int      `json:"areaPixels"` // 搜索区像素数（w*h）
	TemplateW int       `json:"templateW"` // 模板宽（vision）或 0
	TemplateH int       `json:"templateH"` // 模板高（vision）或 0
	Target    string    `json:"target"`    // ocr 目标文字
	Client    string    `json:"client"`    // 调用方 IP
}

// telemetryStats 累计统计指标。
type telemetryStats struct {
	VisionCalls   int64 `json:"visionCalls"`   // 视觉识别总次数
	VisionFound   int64 `json:"visionFound"`   // 视觉命中次数
	VisionTotalMs int64 `json:"visionTotalMs"` // 视觉总耗时
	OcrCalls      int64 `json:"ocrCalls"`      // 文字识别总次数
	OcrFound      int64 `json:"ocrFound"`      // 文字命中次数
	OcrTotalMs    int64 `json:"ocrTotalMs"`    // 文字总耗时
}

const telemetryMaxEntries = 60 // 面板最多保留最近 60 条

// telemetry 全局统计，所有识别 handler 共享。
type telemetry struct {
	mu      sync.Mutex
	stats   telemetryStats
	entries []telemetryEntry
}

func newTelemetry() *telemetry {
	return &telemetry{}
}

// record 记录一次识别调用，自动累计统计并保留最近条目。
func (t *telemetry) record(e telemetryEntry) {
	t.mu.Lock()
	defer t.mu.Unlock()
	e.At = time.Now()
	if e.Kind == "vision" {
		t.stats.VisionCalls++
		t.stats.VisionTotalMs += e.Duration
		if e.Found {
			t.stats.VisionFound++
		}
	} else if e.Kind == "ocr" {
		t.stats.OcrCalls++
		t.stats.OcrTotalMs += e.Duration
		if e.Found {
			t.stats.OcrFound++
		}
	}
	t.entries = append(t.entries, e)
	if len(t.entries) > telemetryMaxEntries {
		t.entries = t.entries[len(t.entries)-telemetryMaxEntries:]
	}
}

// snapshot 返回当前统计与最近条目（供 API 读取）。
func (t *telemetry) snapshot() (telemetryStats, []telemetryEntry) {
	t.mu.Lock()
	defer t.mu.Unlock()
	entries := make([]telemetryEntry, len(t.entries))
	copy(entries, t.entries)
	// 反转：最新在前
	for i, j := 0, len(entries)-1; i < j; i, j = i+1, j-1 {
		entries[i], entries[j] = entries[j], entries[i]
	}
	return t.stats, entries
}

// formatScore 把 ZNCC 分数格式化为两位小数字符串。
func formatScore(s float64) string {
	return fmt.Sprintf("%.2f", s)
}
