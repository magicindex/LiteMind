package main

import (
	"testing"
)

// TestParseOcrTSV 验证 tesseract TSV 解析：跳过表头、过滤空文本/无效框、拼接全文。
func TestParseOcrTSV(t *testing.T) {
	sample := `level	page_num	block_num	par_num	line_num	word_num	left	top	width	height	conf	text
1	1	0	0	0	0	0	0	0	0	-1	
5	1	1	1	1	1	10	20	80	30	95.5	确定
5	1	1	1	1	2	120	20	60	30	90.2	取消
5	1	1	1	1	3	200	20	60	30	-1	
`
	words, allText := parseOcrTSV(sample)
	if len(words) != 2 {
		t.Fatalf("期望 2 个有效词，得到 %d: %+v", len(words), words)
	}
	w0 := words[0]
	if w0.left != 10 || w0.top != 20 || w0.width != 80 || w0.height != 30 {
		t.Fatalf("第一个框坐标错误: %+v", w0)
	}
	if w0.text != "确定" || w0.conf != 95.5 {
		t.Fatalf("第一个框文本/置信度错误: %+v", w0)
	}
	if words[1].text != "取消" {
		t.Fatalf("第二个框文本错误: %+v", words[1])
	}
	// 空 conf=-1 的第三行被过滤。
	if allText != "确定 取消" {
		t.Fatalf("拼接文本错误: %q", allText)
	}
}

// TestNormalizeOcrText 归一化：去空白、全角转半角、小写。
func TestNormalizeOcrText(t *testing.T) {
	cases := []struct{ in, want string }{
		{"hello", "hello"},
		{"HELLO", "hello"},
		{"HE L LO", "hello"},
		{"Ｈｅｌｌｏ", "hello"},      // 全角
		{"确 定", "确定"},            // 中文去空格
		{"ＡＢＣ123", "abc123"},      // 全角字母+数字
	}
	for _, c := range cases {
		if got := normalizeOcrText(c.in); got != c.want {
			t.Errorf("normalize(%q)=%q, want %q", c.in, got, c.want)
		}
	}
}

// TestRecognizeText_EngineMissing 引擎缺失时返回明确错误（而非 panic）。
func TestRecognizeText_EngineMissing(t *testing.T) {
	// 本机测试环境若装了 tesseract，此用例会变成真实识别；只在未装时验证降级路径。
	if ocrAvailable() {
		t.Skip("本机已装 tesseract，跳过引擎缺失降级测试")
	}
	area := make([]byte, 64*64)
	hit, err := recognizeText(area, 64, 64, "测试", 0, 0, "locate")
	if err != errOcrEngineMissing {
		t.Fatalf("期望 errOcrEngineMissing，得到 err=%v hit=%v", err, hit)
	}
}
