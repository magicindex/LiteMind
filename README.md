# 弱机智能 LiteMind

LiteMind 是一套键鼠录制与自动回放工具，由 **Windows / macOS 客户端** 和 **服务端** 组成。服务端可安装为飞牛 fnOS 应用（fpk），也可以用 Docker Compose 一键部署。它把鼠标点击、拖动、键盘输入、文本粘贴和等待等操作保存为可视化积木流程，支持本机回放，也支持由服务端统一管理并下发到多台客户端执行。

## 下载

| 组件 | 当前版本 | 安装包 |
| --- | --- | --- |
| Windows 客户端（x64，自包含单文件） | 2026.12.16.86 | [LiteMind-2026.12.16.86-win-x64.exe](dist/LiteMind-2026.12.16.86-win-x64.exe) |
| macOS 客户端（Intel x64，.app） | 2026.12.12.59 | [LiteMind-2026.12.12.59-osx-x64.zip](dist/LiteMind-2026.12.12.59-osx-x64.zip) |
| 飞牛 fnOS 服务端（x86_64） | 0.1.30 | [cyberzero.litemind-0.1.30.fpk](dist/cyberzero.litemind-0.1.30.fpk) |
| Docker 服务端镜像（x86_64） | 0.1.30 | `ghcr.io/magicindex/litemind:0.1.30`，见 [Docker Compose 一键部署](#docker-compose-一键部署) |

也可以访问发布页面下载已发布版本：[GitHub Releases](https://github.com/magicindex/LiteMind/releases) · [NAS Gitea Releases](http://192.168.3.200:3000/cyberzero/LiteMind/releases)（两处标签与资产保持同步）。

### SHA-256 校验

Windows 客户端：

```text
C8ADFD77EFAD4BA344534E1D10AAC856FF37DF5799500DA1A70A95F8933741BA
```

飞牛 fnOS 安装包：

```text
6121CC59F3AE7BC01518C9D85D01BFFB0FF7D15E3736925E14ACA41EEB407C33
```

macOS 客户端：

```text
0ADE43AD5371EFDDA7D8B4A9795C097DD17EACC74FE9AABD8E05A292DD06A0C0
```

## 主要功能

- **键鼠录制与回放**：支持单击、双击、拖动、快捷键、文本粘贴、等待和鼠标归零。
- **可视化积木流程**：编辑节点名称、坐标、位移、按键和延时，支持排序、复制、粘贴与删除。
- **拖动路径拾取**：拖动节点按「按下记录起点 → 移动预览 → 松开记录终点」一次完成采集，并自动计算位移。
- **快捷键拾取**：点击快捷键节点的「拾取」按钮，直接按下组合键完成录入，按 Esc 取消。
- **坐标现场校准**：通过屏幕浮层重新拾取固定坐标，支持多显示器与 DPI 缩放。
- **单机模式**：不连接服务器也能保存本地项目并手动执行。
- **多终端任务**：服务端保存项目并下发到在线客户端（Windows / macOS），支持循环执行和状态回传。
- **版本检测**：服务端定时对照 GitHub 发布，发现服务端或客户端新版本时在控制台顶部提示并写入系统日志，同时标记仍在使用旧客户端的终端。
- **窗口定位与找图校正**：按窗口标题匹配目标位置，降低窗口移动造成的影响。

## 界面截图

### Windows 客户端主窗口

支持录制、项目保存、单机执行、服务器连接和开机自启。

![Windows 客户端主窗口](docs/screenshots/client-main.png)

### 积木流程编辑

拖动节点显示起点、位移和执行参数；底部工具栏使用图标按钮并提供鼠标悬浮提示。

![积木流程编辑](docs/screenshots/client-flow.png)

### 快捷键拾取

捕获窗口支持 Ctrl、Shift、Alt、Win 组合键，录入后自动回填到当前节点。

![快捷键拾取](docs/screenshots/client-hotkey-picker.png)

## 安装与启动

### Windows 客户端

1. 下载 `LiteMind-2026.12.16.86-win-x64.exe`（单文件自包含）。
2. 双击运行，无需单独安装 .NET 运行时。
3. 仅在单机使用时可直接新建或选择本地项目；需要远程任务时，填写服务器地址并连接。

常用快捷键：`F9` 开始/停止录制，`Esc` 停止录制或执行，`Ctrl+N` 新建录制；录制中 `F2` / `F3` / `F4` 插入人工辅助 / 人工输入 / 人工选择卡片，`F6` 弹窗录入文本并自动粘贴到输入点。所有快捷键可在客户端「快捷键」设置页自定义，保存前自动检测冲突。

### macOS 客户端

1. 下载 `LiteMind-2026.12.12.59-osx-x64.zip`，解压后把 `LiteMind.app` 拖入「应用程序」。
2. 首次打开若被系统拦截：右键 `LiteMind.app` → 打开；或执行 `xattr -dr com.apple.quarantine /Applications/LiteMind.app`。
3. 打开 系统设置 → 隐私与安全性，完成两项授权后重启客户端：
   - **辅助功能**：勾选 LiteMind。未授权时无法录制全局键鼠，`F9` / `F10` / `Esc` 全局热键失效，客户端日志会给出提示。
   - **屏幕录制**：勾选 LiteMind。未授权时找图抓不到窗口内容，会自动回退到录制坐标。
4. 快捷键与 Windows 版一致：`F9` 开始/停止录制，`F10` 单步执行，`Esc` 停止录制或执行。

> 已知限制：当前发布的是 Intel（x86_64）版本，Apple Silicon 需经 Rosetta 运行；多显示器混合缩放按主屏比例统一换算。

### 飞牛 fnOS 服务端

1. 在飞牛应用中心选择手动安装，上传 `cyberzero.litemind-0.1.30.fpk`。
2. 安装完成后，从飞牛桌面打开「弱机智能 LiteMind」。
3. 服务端默认端口为 `7801`；客户端（Windows / macOS）连接地址通常为 `http://飞牛IP:7801`。
4. 在网页管理端创建、编辑并保存项目，再选择在线客户端下发执行。

### Docker Compose 一键部署

除飞牛 fnOS 外，也可以用 Docker 在群晖、威联通、Linux 服务器或任意支持 Docker 的设备上运行服务端。

1. 下载仓库中的 [docker-compose.yml](docker-compose.yml)，放到任意目录。
2. 在同目录新建 `.env`，必须设置管理员密码（未设置时 `docker compose up` 会直接报错退出，不会以默认密码启动）：

```dotenv
LITEMIND_ADMIN_PASSWORD=你的强密码
TAG=0.1.30
```

3. 启动：

```sh
docker compose up -d
```

4. 浏览器访问 `http://设备IP:7801`，Windows 客户端连接地址同样为 `http://设备IP:7801`。

Compose 默认配置说明：

| 配置项 | 默认值 | 说明 |
| --- | --- | --- |
| 端口 | `7801:7801` | 网页管理端与客户端连接端口 |
| 数据卷 | `litemind-data` → `/data` | 保存项目、用户、执行记录与在线拉取的客户端安装包 |
| `LITEMIND_ADMIN_USERNAME` | `admin` | 管理员用户名 |
| `LITEMIND_ADMIN_PASSWORD` | 必填 | 管理员密码，未设置时启动失败；只对首次初始化生效，之后以设置页为准 |
| `restart` | `unless-stopped` | 开机与异常退出后自动拉起 |

常用运维命令：

```sh
docker compose logs -f      # 查看日志
docker compose pull && docker compose up -d   # 升级到最新镜像
docker compose down         # 停止（数据保留在 litemind-data 卷）
```

> 客户端安装包不打包进镜像，服务端会从 GitHub Releases 在线拉取并存入 `/data/client`，因此首次进入「客户端」页需要可访问 GitHub。

> 镜像托管在 GitHub Container Registry（`ghcr.io`）且已公开，可直接 `docker pull`，无需先 `docker login`。

> 执行自动化前请先确认目标窗口和操作内容，避免误操作。执行期间可随时按 `Esc` 停止。

## 从源码构建

### Windows 客户端

需要 .NET 8 SDK：

```powershell
dotnet publish client/src/LiteMind.Client.App/LiteMind.Client.App.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o client/publish/win-x64
```

### macOS 客户端

需要 .NET 8 SDK（脚本不会自动安装）与系统自带的 `sips` / `iconutil` / `codesign`：

```bash
cd client
chmod +x build-macos.sh
./build-macos.sh            # Intel（osx-x64）
./build-macos.sh osx-arm64  # Apple Silicon
```

脚本会执行 publish、组装 `LiteMind.app`、生成 icns 并做 ad-hoc 签名，产物为 `dist/LiteMind-<版本>-<RID>.zip`。

### 飞牛服务端

需要 Go 1.22 或更高版本。在项目根目录交叉编译 Linux x86_64 二进制：

```powershell
$env:GOOS = 'linux'
$env:GOARCH = 'amd64'
$env:CGO_ENABLED = '0'
go -C server build -trimpath -ldflags '-s -w' -o ../packaging/litemind/app/litemind-server .
```

将 `packaging/litemind` 上传到安装了 `fnpack` 的 fnOS 环境后执行（首次需先导入飞牛开发者中心下发的证书与私钥）：

```sh
fnpack cert import -key ./developer.key -crt ./developer.crt
fnpack build
```

`fnpack build` 会使用已导入的开发者证书自动签名，上传飞牛开发者中心必须使用签名包；`--nosign` 仅供本地调试，签名缺失会被拒绝并提示「安装文件缺少可信签名信息」。

## 目录结构

```text
client/                 Windows / macOS 客户端（Avalonia / .NET 8）
server/                 飞牛服务端（Go）与网页管理端
packaging/litemind/     fnOS FPK 打包配置
docs/screenshots/      README 界面截图
dist/                   本次发布的客户端与飞牛安装包
scripts/                构建与部署辅助脚本
docker-compose.yml      Docker 一键部署配置
```

## 更新记录

### 2026-12-16 · 客户端 2026.12.16.86

- 心跳请求增加连接层重试：偶发「发送请求时出错」（连接被重置/连接池旧连接半开）时自动换新连接重试一次，不再直接判定失败。
- 心跳失败日志改为节流：相同错误 60 秒内只记录一条，心跳恢复正常后下次失败会重新记录，避免日志被刷屏。

### 2026-12-16 · 客户端 2026.12.16.85

- 修复关闭窗口到托盘后再次打开时，通知区域出现 2~3 个相同托盘图标的问题：主窗口初始化改为只执行一次，托盘图标创建增加重复保护。

### 2026-12-16 · 服务端 0.1.30

- 手机端全站适配检查与优化：终端、日志、高级、执行记录四个页面原本的多列表格统一改为卡片式布局，字段名与值成对展示，长文本自动换行，状态与按钮按内容宽度显示。
- 顶栏在窄屏收紧控件间距，品牌名不再折行；配合隐藏「下载客户端」按钮，手机端页面无横向滚动。
- 桌面端布局保持不变。

### 2026-12-15 · 服务端 0.1.29

- 手机端执行记录由多列表格改为卡片式布局：每条记录一张卡片，字段名与值成对展示，长文本自动换行，状态与操作按钮按内容宽度显示；桌面端表格保持不变。

### 2026-12-15 · 服务端 0.1.28

- 项目卡片的终端名称合并到各终端对应的任务卡片内，头部只保留已连接终端数量、任务状态、剩余循环与总进度，信息更集中易读；桌面端与手机端一致。

### 2026-12-15 · 服务端 0.1.27

- 手机端（≤700px）顶栏隐藏「下载客户端」按钮及其平台下拉菜单，窄屏不再出现横向滚动；桌面端保持不变。

### 2026-12-15 · 服务端 0.1.26

- 手机端（≤700px）布局优化：顶部三个统计卡片改为一行排列，压缩内边距与字号适配窄屏。
- 手机端隐藏「客户端」安装包模块，标签与面板一并收起，避免手机上出现无关入口。
- 手机端项目卡片改为自适应高度：标题、任务摘要、操作按钮分行排列，新增执行任务总进度（百分比 + 已完成/总循环），各终端状态与当前命令换行完整展示，停止按钮在触屏下常显。
- 桌面端布局保持不变。

### 2026-12-14 · 服务端 0.1.25

- 控制台「执行记录」表格改为固定列宽布局，内容宽度与其它页面保持一致，消除横向滚动条；项目、客户端、当前执行卡片号等长文本以省略号截断，悬浮可查看完整内容。

### 2026-12-14 · 服务端 0.1.24 / 客户端 2026.12.14.84

- 找图算法由 MAE 重写为 ZNCC（零均值归一化互相关），采用梯度粗筛前 16 候选 + ZNCC ±2 精排的两段式搜索，并加入 1.0/0.9/1.1/0.8/1.25 多尺度兜底，纯色区域自动跳过，显著降低误配率。
- 表格行定位：执行期记住每张卡片的命中点作为后续搜索锚点，锚点失效时回退录制坐标；距离先验改为横向 0.12/px、纵向 0.05/px 的同列优先策略，容忍行上移。
- 步进（F10）自动切换精简视图：隐藏标题、提示、积木箱与统一延时，只渲染当前卡片，新增「展开」按钮恢复；上移/下移按钮移到卡片右上角，取消鼠标拖动排序，仅保留按钮与右键菜单排序，避免误触。
- 高精度人工复核弹窗新增「修正坐标」：弹出全屏虚拟鼠标浮层定位到当前落点，拖动点击并回车确认后写回绝对坐标、关闭该卡找图并自动继续执行，Esc 取消则重新弹复核。
- 找图故障弹窗新增「关闭找图并继续」按钮：仅对找图故障出现，点击后把该卡片 findImage 置为 false 并继续执行。
- 稳定性修复：执行收尾 reporter.Dispose 阻塞 UI 改为异步 DisposeAsync；人工「退出任务」后不再继续执行，修复循环重复弹窗；找图移出 UI 线程并加锁串行化缓冲区复用；虚拟鼠标浮层捕获丢失/失焦自动取消，避免 await 挂起；关窗后拦截排队的 F10 回调与步进执行；选中卡片只更新样式而非整页重绘，消除卡顿与右键菜单孤儿；项目 Id 白名单防路径穿越；主窗口隐藏时先还原再弹认证窗，避免屏幕外弹窗。
- 服务端加固：分页 page 上限与 int64 偏移防溢出 panic；login/register/heartbeat 加 MaxBytesReader；HTTP Server 加 WriteTimeout/IdleTimeout；用户列表与执行记录改为锁内取快照、锁外写响应；register/heartbeat/clientByToken 返回 Client 值副本消除数据竞争；logs 清理与追加统一锁顺序，消除丢日志竞态。
- Windows 录制钩子加入耗时监控（>150ms 记日志），窗口定位加入 pid→进程名 60s 缓存。

### 2026-12-13 · macOS 客户端 2026.12.12.59

- 新增 macOS 客户端（Intel x64）：LaunchServices 启动 + 文件锁单实例，覆盖层、窗口定位与开机自启均按 macOS 原生方式实现。
- 客户端平台层抽象为 `IInputService` / `IWindowProbe` / `IOverlay` 与 `PlatformFactory`，Windows 行为不变；找图算法跨平台复用，仅替换抓屏来源。
- macOS 侧基于 P/Invoke 实现：`CGDisplayCreateImage` 截屏找图、`CGEvent` 注入键鼠、`CGEventTap` 录制、`CGWindowListCopyWindowInfo` 定位窗口，剪贴板走 `pbcopy` / `pbpaste`。
- 覆盖层使用 `NSWindow setIgnoresMouseEvents:` + 悬浮层级实现点击穿透，设置前先校验对象类名，避免 Objective-C 异常导致崩溃。
- 修复 macOS 光标隐藏导致的主线程死循环：`CGDisplayHideCursor` 返回 `CGError`（成功为 0），此前的 `while (>= 0)` 写法会让点击、拖动回放卡死界面。
- 修复截图区域越界时的坐标错位：搜索区域越过屏幕边缘时，按裁剪块在原请求区域中的相对位置绘制并对其余部分填 0，避免找图在屏幕边缘返回偏移或错误命中。

### 2026-12-13 · 服务端 0.1.18 ~ 0.1.23 / 客户端 2026.12.12.59 ~ 2026.12.13.70

- 执行记录新增当前执行卡片号与执行命令，日志保留卡片号前缀，并兼容旧客户端日志上报。
- 管理后台新增高级页面，预留服务器视觉识别、执行环境校验、异常恢复与多终端协同调度能力。
- 新增客户端快捷键自定义设置页，可修改全部快捷键，保存前自动检测冲突，保存后立即生效。
- 执行日志改为环形缓冲与限频上报，降低长循环执行的内存增长。

### 2026-12-12 · 服务端 0.1.17 / 客户端 2026.12.12.58

- 积木流程页（Windows 客户端与网页编辑器）右下角新增锁定开关，默认锁定，解锁后才能编辑卡片、积木箱与统一延时。
- 统一卡片小按钮的风格、尺寸与边框颜色；统一延时的对勾按钮改为「同步更新」文字按钮，避免误认为保存。
- 延时时间控件压缩到两位数字宽度 + 秒，避免与卡片右侧按钮重叠；精简顶部说明，只保留重要提示。
- 优化执行内存占用：找图灰度区与积分图缓冲区复用、参考图只解码一次、日志框只保留最近 300 行并按 200ms 批量刷新。
- 修复参考图缓存按步骤 Id 作键的问题：步骤 Id 为空时可能串用模板导致找图偏移，改为按步骤对象缓存并校验模板长度。
- 统一延时可选择「延时执行 / 延时跳转」后一键应用到全部卡片。

### 2026-12-12 · 服务端 0.1.16

- 新增版本检测：服务端定时对照 GitHub 发布，发现服务端或客户端新版本时在控制台顶部提示并写入系统日志，同时标记仍使用旧客户端的终端。

## 许可证

依据 [GPL-3.0](LICENSE) 许可分发。开发者：cyberzero。
