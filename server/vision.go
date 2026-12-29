package main

import "math"

// 服务器视觉识别：把客户端「搜索区灰度图 + 参考图」在服务端重算 ZNCC 匹配，
// 作为客户端本地找图失败/置信度不足时的兜底。算法与客户端 ScreenMatcher 保持同一口径：
// 梯度能量积分图粗筛前 16 候选 → ZNCC ±2 精排 → 多尺度兜底 → 第二候选歧义判定。
// 这样本地与服务端的 Score 阈值、命中坐标语义完全一致，兜底后行为可预测。

// visionMatchResult 是服务端找图返回给客户端的结果，字段名与客户端 IScreenMatcher.Match 返回值一一对应。
type visionMatchResult struct {
	X           int     `json:"x"`           // 命中中心的全局坐标（已叠加搜索区左上角）
	Y           int     `json:"y"`           // 命中中心的全局坐标
	Score       float64 `json:"score"`       // ZNCC 分数：0 完全一致，12 以内可靠，32 以上不可用
	Scale       float64 `json:"scale"`       // 命中时采用的模板尺度
	Ambiguous   bool    `json:"ambiguous"`   // 附近存在另一个几乎同样相似的目标
	SecondX     int     `json:"secondX"`     // 第二候选全局坐标（无则 0）
	SecondY     int     `json:"secondY"`     // 第二候选全局坐标
	SecondScore float64 `json:"secondScore"` // 第二候选分数（无则 100）
}

// 与客户端 ScreenMatcher 相同的常量，保证阈值口径一致。
const (
	visionMinEdgeRatio       = 0.45   // 候选区域梯度能量 / 模板梯度能量 的最低比值
	visionConfidentScore     = 12.0   // ZNCC 分数达到即认为可靠
	visionCoarseCandidates   = 16     // 粗筛保留候选数
	visionDistanceWeightX    = 0.12   // 距离先验：横向每 1px 加 0.12 分
	visionDistanceWeightY    = 0.05   // 距离先验：纵向每 1px 加 0.05 分
	visionAmbiguityScoreGap  = 4.0    // 第二候选与最佳候选分差小于此值视为歧义
)

// visionFallbackScales 录制尺度不可信时依次尝试的备用尺度（DPI/界面缩放变化）。
var visionFallbackScales = []float64{0.9, 1.1, 0.8, 1.25}

// visionTemplateModel 缓存模板统计量：梯度能量、灰度均值、灰度离差平方和。
type visionTemplateModel struct {
	edgeSum float64
	mean    float64
	sqDev   float64
}

// matchRegion 在给定的搜索区灰度图 area（宽 aw、高 ah，灰度单字节）中搜索参考图 template（tw×th）。
// areaLeft/areaTop 是搜索区在屏幕上的全局左上角；centerX/centerY 是搜索中心（录制坐标/锚点），
// 用于距离先验惩罚；radius 仅用于与客户端保持一致的搜索范围说明（实际搜索区已由 area 给定）。
// 返回 nil 表示无可靠候选（纯色区、特征不足或全部候选超过阈值），由调用方回退原坐标。
func matchRegion(template []byte, tw, th int, area []byte, aw, ah, areaLeft, areaTop, centerX, centerY, radius int) *visionMatchResult {
	_ = radius // 搜索范围已由 area 尺寸决定，radius 仅为接口对称保留
	if tw <= 0 || th <= 0 || tw > 512 || th > 512 || int64(tw)*int64(th) > 1<<20 || len(template) < tw*th {
		return nil
	}
	if aw < tw || ah < th || len(area) < aw*ah {
		return nil
	}

	model := computeVisionModel(template, tw, th)
	// 模板本身没有边缘（纯色块）→ 无法与背景区分，直接放弃。
	if model.edgeSum < 1.0 || model.sqDev < 1.0 {
		return nil
	}

	best := visionSearch(template, tw, th, model, area, aw, ah, areaLeft, areaTop, centerX, centerY, 1.0)
	if best != nil && best.Score <= visionConfidentScore {
		return best
	}
	// 录制尺度不够可信：换几个备用尺度再找。
	for _, scale := range visionFallbackScales {
		scaled, nw, nh := visionResample(template, tw, th, scale)
		if nw <= 4 || nh <= 4 {
			continue
		}
		hit := visionSearch(scaled, nw, nh, computeVisionModel(scaled, nw, nh), area, aw, ah, areaLeft, areaTop, centerX, centerY, scale)
		if hit == nil {
			continue
		}
		// 只有明显更好才替换，避免备用尺度用更差的匹配顶掉录制尺度。
		if best == nil || hit.Score < best.Score-0.5 {
			best = hit
		}
		if best.Score <= visionConfidentScore {
			break
		}
	}
	return best
}

// visionSearch 在指定尺度下搜索：粗筛出候选后 ZNCC 精排，并做歧义判定。
// area 是整幅搜索区灰度图；命中返回全局坐标，nil 表示本尺度无可靠候选。
func visionSearch(tpl []byte, tw, th int, model visionTemplateModel, area []byte, aw, ah, areaLeft, areaTop, centerX, centerY int, scale float64) *visionMatchResult {
	maxX := aw - tw
	maxY := ah - th
	if maxX < 0 || maxY < 0 {
		return nil
	}

	integral := make([]int64, (aw+1)*(ah+1))
	fillGradientIntegral(area, aw, ah, integral)

	stride := aw + 1
	minEdge := model.edgeSum * visionMinEdgeRatio
	// 搜索中心在搜索区内的位置（= 录制坐标在区域内的位置），用于距离惩罚。
	centerInAreaX := centerX - areaLeft - tw/2
	centerInAreaY := centerY - areaTop - th/2

	// ---- 粗筛：步长 2 的降采样 MAE，只保留前 visionCoarseCandidates 个候选 ----
	poolRank := make([]float64, visionCoarseCandidates)
	poolX := make([]int, visionCoarseCandidates)
	poolY := make([]int, visionCoarseCandidates)
	poolCount := 0
	worstRank := 1e300

	for y := 0; y <= maxY; y += 2 {
		for x := 0; x <= maxX; x += 2 {
			if rectEdgeSum(integral, stride, x, y, x+tw, y+th) < int64(minEdge) {
				continue
			}
			mae := sampledMae(area, aw, tpl, tw, th, x, y, worstRank)
			if mae == 1e300 {
				continue
			}
			rank := mae + distancePenalty(x, y, centerInAreaX, centerInAreaY)
			if poolCount < visionCoarseCandidates {
				poolRank[poolCount] = rank
				poolX[poolCount] = x
				poolY[poolCount] = y
				poolCount++
				if poolCount == visionCoarseCandidates {
					worstRank = maxOf(poolRank, poolCount)
				}
			} else if rank < worstRank {
				slot := indexOfMax(poolRank, poolCount)
				poolRank[slot] = rank
				poolX[slot] = x
				poolY[slot] = y
				worstRank = maxOf(poolRank, poolCount)
			}
		}
	}
	if poolCount == 0 {
		return nil // 全区域纯色，没有候选通过结构门控
	}

	// ---- 精排 1：每个候选 ±2 邻域内 ZNCC 打分，取最优 ----
	bestRank := 1e300
	bestScore := 1e300
	bestX := 0
	bestY := 0
	for i := 0; i < poolCount; i++ {
		fromY := max(0, poolY[i]-2)
		toY := min(maxY, poolY[i]+2)
		fromX := max(0, poolX[i]-2)
		toX := min(maxX, poolX[i]+2)
		for y := fromY; y <= toY; y++ {
			for x := fromX; x <= toX; x++ {
				score := znccScore(area, aw, tpl, tw, th, x, y, model)
				if score == 1e300 {
					continue
				}
				rank := score + distancePenalty(x, y, centerInAreaX, centerInAreaY)
				if rank < bestRank {
					bestRank = rank
					bestScore = score
					bestX = x
					bestY = y
				}
			}
		}
	}
	if bestScore == 1e300 {
		return nil
	}

	// ---- 精排 2：找第二「明显分离」的候选，判断是否多个相似目标 ----
	separation := max(12, min(tw, th)*2/3)
	secondScore := 1e300
	secondX := 0
	secondY := 0
	for i := 0; i < poolCount; i++ {
		fromY := max(0, poolY[i]-2)
		toY := min(maxY, poolY[i]+2)
		fromX := max(0, poolX[i]-2)
		toX := min(maxX, poolX[i]+2)
		for y := fromY; y <= toY; y++ {
			for x := fromX; x <= toX; x++ {
				if absInt(x-bestX) < separation && absInt(y-bestY) < separation {
					continue
				}
				score := znccScore(area, aw, tpl, tw, th, x, y, model)
				if score < secondScore {
					secondScore = score
					secondX = x
					secondY = y
				}
			}
		}
	}

	ambiguous := secondScore <= bestScore+visionAmbiguityScoreGap
	res := &visionMatchResult{
		X:         areaLeft + bestX + tw/2,
		Y:         areaTop + bestY + th/2,
		Score:     bestScore,
		Scale:     scale,
		Ambiguous: ambiguous,
	}
	if secondScore == 1e300 {
		res.SecondX = 0
		res.SecondY = 0
		res.SecondScore = 100.0
	} else {
		res.SecondX = areaLeft + secondX + tw/2
		res.SecondY = areaTop + secondY + th/2
		res.SecondScore = secondScore
	}
	return res
}

// znccScore ZNCC 分数：50×(1-归一化互相关)，0 完全一致。区域几乎纯色时方差过小返回 MaxValue。
func znccScore(area []byte, areaWidth int, tpl []byte, tw, th, ox, oy int, model visionTemplateModel) float64 {
	n := float64(tw * th)
	var sumA, sumA2, sumAT float64
	for y := 0; y < th; y++ {
		areaRow := (oy+y)*areaWidth + ox
		tplRow := y * tw
		for x := 0; x < tw; x++ {
			a := float64(area[areaRow+x])
			sumA += a
			sumA2 += a * a
			sumAT += a * float64(tpl[tplRow+x])
		}
	}
	meanA := sumA / n
	varA := sumA2 - n*meanA*meanA
	if varA < 25.0 {
		return 1e300
	}
	ncc := (sumAT - n*meanA*model.mean) / math.Sqrt(varA*model.sqDev)
	ncc = math.Min(1.0, math.Max(-1.0, ncc))
	return 50.0 * (1.0 - ncc)
}

// distancePenalty 离搜索中心越远排序代价越高；横向比纵向重罚（表格逐行只纵向偏移）。
func distancePenalty(x, y, centerX, centerY int) float64 {
	return visionDistanceWeightX*float64(absInt(x-centerX)) + visionDistanceWeightY*float64(absInt(y-centerY))
}

// sampledMae 降采样 MAE（行列各取一半像素）：粗筛排序用。abortAbove 为仍可能进候选池的最大 MAE。
func sampledMae(area []byte, areaWidth int, tpl []byte, tw, th, ox, oy int, abortAbove float64) float64 {
	samples := float64(((tw + 1) / 2) * ((th + 1) / 2))
	abortSum := 1e300
	if abortAbove < 1e300 {
		abortSum = abortAbove * samples
	}
	var sum int64
	for y := 0; y < th; y += 2 {
		areaRow := (oy+y)*areaWidth + ox
		tplRow := y * tw
		for x := 0; x < tw; x += 2 {
			d := int64(area[areaRow+x]) - int64(tpl[tplRow+x])
			if d < 0 {
				d = -d
			}
			sum += d
			if float64(sum) > abortSum {
				return 1e300
			}
		}
	}
	return float64(sum) / samples
}

// fillGradientIntegral 区域梯度能量积分图：任意矩形边缘能量 O(1) 求得。
func fillGradientIntegral(px []byte, w, h int, integral []int64) {
	stride := w + 1
	for i := 0; i < stride; i++ {
		integral[i] = 0
	}
	for y := 1; y <= h; y++ {
		integral[y*stride] = 0
	}
	for y := 0; y < h; y++ {
		var rowSum int64
		rowBase := y * w
		upBase := (y - 1) * w
		if y == 0 {
			upBase = 0
		}
		downBase := (y + 1) * w
		if y == h-1 {
			downBase = rowBase
		}
		for x := 0; x < w; x++ {
			l := px[rowBase+max(0, x-1)]
			r := px[rowBase+min(w-1, x+1)]
			u := px[upBase+x]
			d := px[downBase+x]
			gx := int64(r) - int64(l)
			gy := int64(d) - int64(u)
			g := gx
			if g < 0 {
				g = -g
			}
			gyAbs := gy
			if gyAbs < 0 {
				gyAbs = -gyAbs
			}
			g += gyAbs
			rowSum += g
			integral[(y+1)*stride+(x+1)] = integral[y*stride+(x+1)] + rowSum
		}
	}
}

func rectEdgeSum(integral []int64, stride, x0, y0, x1, y1 int) int64 {
	return integral[y1*stride+x1] - integral[y0*stride+x1] - integral[y1*stride+x0] + integral[y0*stride+x0]
}

// computeVisionModel 计算模板统计量：梯度能量、灰度均值、灰度离差平方和。
func computeVisionModel(px []byte, w, h int) visionTemplateModel {
	var edgeSum int64
	var sum, sum2 float64
	rowBase := 0
	for y := 0; y < h; y++ {
		upBase := (y - 1) * w
		if y == 0 {
			upBase = 0
		}
		downBase := (y + 1) * w
		if y == h-1 {
			downBase = rowBase
		}
		for x := 0; x < w; x++ {
			v := px[rowBase+x]
			sum += float64(v)
			sum2 += float64(v) * float64(v)
			l := px[rowBase+max(0, x-1)]
			r := px[rowBase+min(w-1, x+1)]
			u := px[upBase+x]
			d := px[downBase+x]
			gx := int64(r) - int64(l)
			gy := int64(d) - int64(u)
			g := gx
			if g < 0 {
				g = -g
			}
			gyAbs := gy
			if gyAbs < 0 {
				gyAbs = -gyAbs
			}
			edgeSum += g + gyAbs
		}
		rowBase += w
	}
	n := float64(w * h)
	mean := sum / n
	return visionTemplateModel{edgeSum: float64(edgeSum), mean: mean, sqDev: max(0, sum2-n*mean*mean)}
}

// visionResample 按比例双线性缩放模板，用于 DPI/界面缩放不一致的备用尺度搜索。
func visionResample(src []byte, w, h int, scale float64) ([]byte, int, int) {
	nw := max(3, int(math.Round(float64(w)*scale)))
	nh := max(3, int(math.Round(float64(h)*scale)))
	dst := make([]byte, nw*nh)
	for y := 0; y < nh; y++ {
		sy := math.Min(float64(h-1), math.Max(0.0, (float64(y)+0.5)/scale-0.5))
		y0 := int(sy)
		y1 := min(h-1, y0+1)
		fy := sy - float64(y0)
		for x := 0; x < nw; x++ {
			sx := math.Min(float64(w-1), math.Max(0.0, (float64(x)+0.5)/scale-0.5))
			x0 := int(sx)
			x1 := min(w-1, x0+1)
			fx := sx - float64(x0)
			top := float64(src[y0*w+x0])*(1-fx) + float64(src[y0*w+x1])*fx
			bottom := float64(src[y1*w+x0])*(1-fx) + float64(src[y1*w+x1])*fx
			dst[y*nw+x] = byte(math.Min(255.0, math.Max(0.0, math.Round(top*(1-fy)+bottom*fy))))
		}
	}
	return dst, nw, nh
}

func maxOf(values []float64, count int) float64 {
	m := values[0]
	for i := 1; i < count; i++ {
		if values[i] > m {
			m = values[i]
		}
	}
	return m
}

func indexOfMax(values []float64, count int) int {
	index := 0
	for i := 1; i < count; i++ {
		if values[i] > values[index] {
			index = i
		}
	}
	return index
}

func absInt(v int) int {
	if v < 0 {
		return -v
	}
	return v
}
