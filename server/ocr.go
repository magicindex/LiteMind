package main

import (
	"bytes"
	"context"
	"errors"
	"image"
	"image/png"
	"os"
	"os/exec"
	"strconv"
	"strings"
	"time"
	"unicode"
)

// errOcrEngineMissing 系统未安装 tesseract CLI 时返回，让客户端走「跳过」而非崩溃。
var errOcrEngineMissing = errors.New("ocr engine tesseract not available")

// 服务器文字识别（OCR）：把客户端搜索区灰度图写成 PNG，调 tesseract CLI 识别，
// 解析 TSV 文字框，匹配目标词并返回其全局中心坐标。用于「定位文字 / 文字附近偏移点击 / 文字存在判断」。
//
// 引擎选型：tesseract 5.x CLI（apt 安装 tesseract-ocr + chi_sim）。服务端保持纯 Go，
// 仅通过子进程复用系统已装的 OCR 引擎；引擎缺失时接口明确降级，客户端回退。

// ocrWord 是 TSV 里解析出的一个文字框。
type ocrWord struct {
	left, top, width, height int
	conf                     float64
	text                     string
}

// ocrResult 是定位到的目标词结果。
type ocrResult struct {
	X       int     `json:"x"`       // 命中文字框中心的全局坐标
	Y       int     `json:"y"`       // 命中文字框中心的全局坐标
	W       int     `json:"w"`       // 文字框宽高
	H       int     `json:"h"`       // 文字框宽高
	Conf    float64 `json:"conf"`    // 置信度（0-100）
	Text    string  `json:"text"`    // 命中的原文
	AllText string  `json:"allText"` // 整区识别出的全部文本（供判断/调试）
}

// ocrAvailable 探测系统是否装了 tesseract CLI。
// 服务端跑在 appcenter 沙箱里，PATH 常不含 /usr/bin，因此优先硬编码常见安装路径。
func ocrAvailable() bool {
	for _, p := range []string{"/usr/bin/tesseract", "/usr/local/bin/tesseract"} {
		if info, err := os.Stat(p); err == nil && !info.IsDir() {
			return true
		}
	}
	_, err := exec.LookPath("tesseract")
	return err == nil
}

// ocrBinary 返回 tesseract 可执行文件路径（优先硬编码，回退 PATH 查找）。
func ocrBinary() string {
	for _, p := range []string{"/usr/bin/tesseract", "/usr/local/bin/tesseract"} {
		if info, err := os.Stat(p); err == nil && !info.IsDir() {
			return p
		}
	}
	if p, err := exec.LookPath("tesseract"); err == nil {
		return p
	}
	return "tesseract"
}

// recognizeText 在搜索区灰度图 area（宽 w、高 h）中识别文字，匹配 target（子串/相等，归一化后）。
// areaLeft/areaTop 是搜索区全局左上角；返回 nil 表示未匹配到目标词。
// mode=locate 时返回命中框坐标；mode=exists 时只看是否存在（用 AllText 或命中即可）。
func recognizeText(area []byte, w, h int, target string, areaLeft, areaTop int, mode string) (*ocrResult, error) {
	if w <= 0 || h <= 0 || len(area) < w*h {
		return nil, nil
	}
	if !ocrAvailable() {
		return nil, errOcrEngineMissing
	}
	pngBytes, err := grayToPNG(area, w, h)
	if err != nil {
		return nil, err
	}
	tmp, err := os.CreateTemp("", "lm-ocr-*.png")
	if err != nil {
		return nil, err
	}
	defer os.Remove(tmp.Name())
	if _, err := tmp.Write(pngBytes); err != nil {
		tmp.Close()
		return nil, err
	}
	tmp.Close()

	// tesseract <img> stdout --psm 6 -l chi_sim+eng tsv
	ctx, cancel := context.WithTimeout(context.Background(), 15*time.Second)
	defer cancel()
	cmd := exec.CommandContext(ctx, ocrBinary(), tmp.Name(), "stdout", "--psm", "6", "-l", "chi_sim+eng", "tsv")
	// 沙箱环境可能找不到 tessdata 目录，显式指定到 traineddata 所在目录。
	cmd.Env = append(os.Environ(), "TESSDATA_PREFIX=/usr/share/tesseract-ocr/5/tessdata")
	var out bytes.Buffer
	cmd.Stdout = &out
	cmd.Stderr = &bytes.Buffer{}
	if err := cmd.Run(); err != nil {
		return nil, err
	}

	words, allText := parseOcrTSV(out.String())
	if len(words) == 0 {
		return &ocrResult{AllText: allText}, nil
	}

	// exists 模式：只要整区文本包含目标词即算存在。
	if mode == "exists" {
		if normalizeOcrText(allText) == "" {
			return &ocrResult{AllText: allText}, nil
		}
		if strings.Contains(normalizeOcrText(allText), normalizeOcrText(target)) {
			return &ocrResult{AllText: allText, Conf: 100, Text: target}, nil
		}
		return &ocrResult{AllText: allText}, nil
	}

	// locate 模式：逐词匹配目标词（归一化子串），取第一个命中。
	normTarget := normalizeOcrText(target)
	for _, word := range words {
		if word.conf < 0 {
			continue
		}
		if strings.Contains(normalizeOcrText(word.text), normTarget) ||
			strings.Contains(normTarget, normalizeOcrText(word.text)) {
			return &ocrResult{
				X: areaLeft + word.left + word.width/2,
				Y: areaTop + word.top + word.height/2,
				W: word.width,
				H: word.height,
				Conf: word.conf,
				Text: word.text,
				AllText: allText,
			}, nil
		}
	}
	return &ocrResult{AllText: allText}, nil
}

// parseOcrTSV 解析 tesseract tsv 输出：列序 level page block par line word_num left top width height conf text。
// 返回所有有效文字框，以及整区拼接文本（按 word 以空格连接）。
func parseOcrTSV(tsv string) ([]ocrWord, string) {
	var words []ocrWord
	var textParts []string
	lines := strings.Split(tsv, "\n")
	for i, line := range lines {
		if i == 0 {
			continue // 表头
		}
		fields := strings.Split(line, "\t")
		if len(fields) < 12 {
			continue
		}
		left, err1 := strconv.Atoi(strings.TrimSpace(fields[6]))
		top, err2 := strconv.Atoi(strings.TrimSpace(fields[7]))
		width, err3 := strconv.Atoi(strings.TrimSpace(fields[8]))
		height, err4 := strconv.Atoi(strings.TrimSpace(fields[9]))
		conf, err5 := strconv.ParseFloat(strings.TrimSpace(fields[10]), 64)
		text := strings.TrimSpace(fields[11])
		if err1 != nil || err2 != nil || err3 != nil || err4 != nil || err5 != nil {
			continue
		}
		if text == "" || width <= 0 || height <= 0 {
			continue
		}
		words = append(words, ocrWord{left: left, top: top, width: width, height: height, conf: conf, text: text})
		textParts = append(textParts, text)
	}
	return words, strings.Join(textParts, " ")
}

// normalizeOcrText 归一化：去全部空白、全角转半角、转小写，用于模糊匹配（OCR 常认错空格/大小写/全半角）。
func normalizeOcrText(s string) string {
	var b strings.Builder
	for _, r := range s {
		if unicode.IsSpace(r) {
			continue
		}
		// 全角 ASCII（U+FF01..U+FF5E）转半角
		if r >= 0xFF01 && r <= 0xFF5E {
			r = r - 0xFEE0
		}
		b.WriteRune(unicode.ToLower(r))
	}
	return b.String()
}

// grayToPNG 把灰度单字节图编码为 PNG（标准库，无外部依赖）。
func grayToPNG(gray []byte, w, h int) ([]byte, error) {
	img := image.NewGray(image.Rect(0, 0, w, h))
	copy(img.Pix, gray)
	var buf bytes.Buffer
	if err := png.Encode(&buf, img); err != nil {
		return nil, err
	}
	return buf.Bytes(), nil
}
