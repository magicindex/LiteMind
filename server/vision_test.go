package main

import (
	"math"
	"testing"
)

// buildSearchArea 构造一幅已知搜索区灰度图：背景为浅灰，在 (offX, offY) 处贴一个有明显边缘的图案作为模板。
// 返回整幅 area、模板、以及模板的宽高。
func buildSearchArea(tw, th int) (area []byte, aw, ah int, template []byte) {
	aw, ah = 120, 120
	area = make([]byte, aw*ah)
	// 背景：浅灰且带平缓渐变（避免纯纯色），但整体方差不大。
	for y := 0; y < ah; y++ {
		for x := 0; x < aw; x++ {
			area[y*aw+x] = byte(200 + (x % 3))
		}
	}
	// 模板：一个黑白交替方块，边缘丰富，保证梯度能量足够。
	template = make([]byte, tw*th)
	offX, offY := 50, 40
	for y := 0; y < th; y++ {
		for x := 0; x < tw; x++ {
			v := byte(40)
			if (x+y)%2 == 0 {
				v = byte(230)
			}
			template[y*tw+x] = v
			area[(offY+y)*aw+(offX+x)] = v
		}
	}
	return area, aw, ah, template
}

// TestMatchRegion_FindExactTemplate 模板原样贴在搜索区已知位置，服务端应命中该位置，坐标误差 ≤2px。
func TestMatchRegion_FindExactTemplate(t *testing.T) {
	tw, th := 12, 10
	area, aw, ah, template := buildSearchArea(tw, th)
	// 模板中心应在 offX + tw/2 = 56，offY + th/2 = 45。
	areaLeft, areaTop := 0, 0
	centerX, centerY := 56, 45 // 搜索中心正好是真实中心 → 理想情况
	hit := matchRegion(template, tw, th, area, aw, ah, areaLeft, areaTop, centerX, centerY, 60)
	if hit == nil {
		t.Fatal("期望命中模板，但返回 nil")
	}
	// 命中中心应约为 (56, 45)。
	if math.Abs(float64(hit.X-56)) > 2 || math.Abs(float64(hit.Y-45)) > 2 {
		t.Fatalf("命中坐标 (%d,%d) 偏离期望 (56,45) 超过 2px，score=%.2f", hit.X, hit.Y, hit.Score)
	}
	if hit.Score > visionConfidentScore {
		t.Fatalf("原样模板 score=%.2f 应 ≤ %.0f", hit.Score, visionConfidentScore)
	}
}

// TestMatchRegion_PureColorTemplate 纯色模板无梯度能量，应返回 nil（无法与背景区分）。
func TestMatchRegion_PureColorTemplate(t *testing.T) {
	area, aw, ah, _ := buildSearchArea(12, 10)
	template := make([]byte, 12*10) // 全 128，纯色
	for i := range template {
		template[i] = 128
	}
	hit := matchRegion(template, 12, 10, area, aw, ah, 0, 0, 56, 45, 60)
	if hit != nil {
		t.Fatalf("纯色模板应返回 nil，却返回 %+v", hit)
	}
}

// TestMatchRegion_InvalidSize 尺寸超界应返回 nil（防御）。
func TestMatchRegion_InvalidSize(t *testing.T) {
	area, aw, ah, _ := buildSearchArea(12, 10)
	big := make([]byte, 600*600) // 超 512 限制
	hit := matchRegion(big, 600, 600, area, aw, ah, 0, 0, 56, 45, 60)
	if hit != nil {
		t.Fatalf("超大尺寸模板应返回 nil，却返回 %+v", hit)
	}
	// 模板尺寸与数据长度不符。
	hit2 := matchRegion([]byte{1, 2, 3}, 12, 10, area, aw, ah, 0, 0, 56, 45, 60)
	if hit2 != nil {
		t.Fatalf("模板数据不足应返回 nil，却返回 %+v", hit2)
	}
}

// TestVisionSearch_CoarseStep 粗筛在步长 2 下也能收敛到真实候选（用上面同样的合成图）。
func TestVisionSearch_CoarseStep(t *testing.T) {
	tw, th := 12, 10
	area, aw, ah, template := buildSearchArea(tw, th)
	model := computeVisionModel(template, tw, th)
	hit := visionSearch(template, tw, th, model, area, aw, ah, 0, 0, 56, 45, 1.0)
	if hit == nil {
		t.Fatal("visionSearch 期望命中，返回 nil")
	}
	if math.Abs(float64(hit.X-56)) > 4 || math.Abs(float64(hit.Y-45)) > 4 {
		t.Fatalf("visionSearch 命中 (%d,%d) 偏离 (56,45) 超过 4px", hit.X, hit.Y)
	}
}
