# 弱机智能 LiteMind

LiteMind 是一套键鼠录制与自动回放工具，由 **Windows 客户端** 和 **服务端** 组成。服务端可安装为飞牛 fnOS 应用（fpk），也可以用 Docker Compose 一键部署。它把鼠标点击、拖动、键盘输入、文本粘贴和等待等操作保存为可视化积木流程，支持本机回放，也支持由服务端统一管理并下发到多台客户端执行。

## 下载

| 组件 | 当前版本 | 安装包 |
| --- | --- | --- |
| Windows 客户端（x64，自包含单文件） | 2026.12.11.35 | [LiteMind.Client-2026.12.11.35-win-x64.exe](dist/LiteMind.Client-2026.12.11.35-win-x64.exe) |
| 飞牛 fnOS 服务端（x86_64） | 0.1.14 | [cyberzero.litemind-0.1.14.fpk](dist/cyberzero.litemind-0.1.14.fpk) |
| Docker 服务端镜像（x86_64） | 0.1.14 | `ghcr.io/magicindex/litemind:0.1.14`，见 [Docker Compose 一键部署](#docker-compose-一键部署) |

也可以访问仓库的 [Releases](https://github.com/magicindex/LiteMind/releases) 页面下载已发布版本。

### SHA-256 校验

Windows 客户端：

```text
B285F9F87469D95710C67D8F9417409C602D44B4B4D6CF42AB107DFF4DB193BD
```

飞牛 fnOS 安装包：

```text
1640F26EA3F4993F4571E2629B5A2B82FDFFA93A40456B97CA01D46B5A1CC8D3
```

## 主要功能

- **键鼠录制与回放**：支持单击、双击、拖动、快捷键、文本粘贴、等待和鼠标归零。
- **可视化积木流程**：编辑节点名称、坐标、位移、按键和延时，支持排序、复制、粘贴与删除。
- **拖动路径拾取**：拖动节点按「按下记录起点 → 移动预览 → 松开记录终点」一次完成采集，并自动计算位移。
- **快捷键拾取**：点击快捷键节点的「拾取」按钮，直接按下组合键完成录入，按 Esc 取消。
- **坐标现场校准**：通过屏幕浮层重新拾取固定坐标，支持多显示器与 DPI 缩放。
- **单机模式**：不连接服务器也能保存本地项目并手动执行。
- **多终端任务**：服务端保存项目并下发到在线 Windows 客户端，支持循环执行和状态回传。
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

1. 下载 `LiteMind.Client-2026.12.11.35-win-x64.exe`（单文件自包含）。
2. 双击运行，无需单独安装 .NET 运行时。
3. 仅在单机使用时可直接新建或选择本地项目；需要远程任务时，填写服务器地址并连接。

常用快捷键：`F9` 开始/停止录制，`Esc` 停止录制或执行，`Ctrl+N` 新建录制。

### 飞牛 fnOS 服务端

1. 在飞牛应用中心选择手动安装，上传 `cyberzero.litemind-0.1.14.fpk`。
2. 安装完成后，从飞牛桌面打开「弱机智能 LiteMind」。
3. 服务端默认端口为 `7801`；Windows 客户端连接地址通常为 `http://飞牛IP:7801`。
4. 在网页管理端创建、编辑并保存项目，再选择在线客户端下发执行。

### Docker Compose 一键部署

除飞牛 fnOS 外，也可以用 Docker 在群晖、威联通、Linux 服务器或任意支持 Docker 的设备上运行服务端。

1. 下载仓库中的 [docker-compose.yml](docker-compose.yml)，放到任意目录。
2. 在同目录新建 `.env`，必须设置管理员密码（未设置时 `docker compose up` 会直接报错退出，不会以默认密码启动）：

```dotenv
LITEMIND_ADMIN_PASSWORD=你的强密码
TAG=0.1.14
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

> 镜像托管在 GitHub Container Registry（`ghcr.io`）。若 `docker compose up -d` 提示 `unauthorized`，说明该镜像当前未公开：可在 GitHub 的 Packages 设置中将其改为 Public，或先执行 `docker login ghcr.io`（用户名填 GitHub 账号，密码填具备 `read:packages` 权限的 Personal Access Token）再启动。

> 执行自动化前请先确认目标窗口和操作内容，避免误操作。执行期间可随时按 `Esc` 停止。

## 从源码构建

### Windows 客户端

需要 .NET 8 SDK：

```powershell
dotnet publish client/src/LiteMind.Client.App/LiteMind.Client.App.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o client/publish/win-x64
```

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
client/                 Windows 客户端（Avalonia / .NET 8）
server/                 飞牛服务端（Go）与网页管理端
packaging/litemind/     fnOS FPK 打包配置
docs/screenshots/      README 界面截图
dist/                   本次发布的客户端与飞牛安装包
scripts/                构建与部署辅助脚本
docker-compose.yml      Docker 一键部署配置
```

## 许可证

依据 [GPL-3.0](LICENSE) 许可分发。开发者：cyberzero。
