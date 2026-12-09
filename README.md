# PICOSpacePro 文件互传（PICO OS 6 跨屏文件互通）

本项目由 **UEXM（B站晓梦 · 一名VR个人开发者）** 个人开发的免费开源项目（MIT License）。  
📺 **B站使用教程**：[PICOSpacePro免费开源项目-VR电脑文件互通，自定义虚拟屏幕预告](https://www.bilibili.com/video/BV1a9CFzEE2o/)  
联系方式：QQ `1072858513` · 微信 `a1072858513` · 邮箱 `a134448643@gmail.com` / `1072858513@qq.com`

> **AI 二次开发速读入口**：将本仓库拖入任意 AI 编程工具（Antigravity / Codex / Cursor / Claude Code）并阅读本文件即可直接修改与编译。

---

## 1. 核心功能与交互规范

- **双向「选中 → 移标 → 左键确认 / 右键取消」**
  - **电脑 → 头显**：在 Windows 桌面或资源管理器选中**文件**（自动忽略文件夹，防误导大目录）→ 光标移入头显 App → 左键确认导入（分类页按文件类型自动归类到对应系统目录 / `/sdcard/文件互通`；目录页直接写入当前或悬停文件夹），右键取消。
  - **头显 → 电脑**：在头显 App 点选或框选文件/文件夹 → 光标移到电脑桌面或资源管理器文件夹 → 左键确认发送（直写目录，点击非桌面/文件夹的其他软件窗口不会误触发），电脑端右键或 `ESC` 取消并同步取消头显勾选。
  - **传输中途取消**：导入或发送大文件时，头显顶部显示进度与「取消」按钮，立即中断 HTTP 流并清理 `.part` 残片。
- **头显空间 App（`文件互通`）**
  - PICO OS 6 原生毛玻璃窗口（`34dp` 圆角 + `Material.Regular`）与原生 3D 分层悬停图标（`icon.3d.list` + `icon.sdf.list`）。
  - 类 Windows 资源管理器操作：框选、Ctrl/Shift 多选、拖入子文件夹/左侧快捷位置/上一级按钮移动、右键菜单（打开/固定/重命名/新建文件夹/删除）、双击名称原地改名、`F2` / `Delete` / `Ctrl+A`、截图录屏实时自动刷新。
- **PC 端（`PICOSpacePro文件互传.exe`）**
  - 纯 C# `.NET Framework 4.8` 单文件原生程序（~195 KB，零外部依赖，免管理员运行），支持低功耗休眠待命、首次头显配对授权（本地持久信任，可在托盘清除）、开机静默自启、关闭隐藏托盘、一键防火墙放行、专用/公用网络检测修复、多屏/虚拟屏跟随鼠标弹出与 Per-Monitor DPI 自适应；头显左下角点击「已联动」胶囊可直接唤出电脑端设置窗口。
- **macOS 端（`mac/` · Beta）**
  - 纯原生 Swift / AppKit（Universal `arm64 + x86_64`，零第三方依赖，与现有 PICO OS 6 头显 APK 完全兼容无需升级 APK）。支持双向互传（桌面与 Finder 文件夹直写，严格忽略 QQ/微信等第三方应用，且窗口无法唯一确认时停止发送防错写）、HMAC-SHA256 双向挑战配对、菜单栏常驻、开机静默自启（LaunchAgent）、头显端唤出 Mac 设置窗口与一键复制诊断日志。首次使用需在「系统设置 → 隐私与安全性」授予**辅助功能**与**自动化（访达）**权限；由于未购买 Apple 开发者签名与公证，首次打开如提示无法验证开发者，请按 Apple 官方流程在「系统设置 → 隐私与安全性」底部点击**「仍要打开」**（或在终端执行 `xattr -dr com.apple.quarantine "/Applications/PICOSpacePro文件互传.app"`）。

---

## 2. 仓库结构与关键文件

```text
PicoSpatialFileLink/
├── README.md                                  # 唯一说明与 AI 对接文档
├── LICENSE                                    # MIT 协议
├── pc/
│   ├── build.ps1                              # 一键编译 -> pc/dist/PICOSpacePro文件互传.exe
│   ├── assets/app.ico                         # 双端同步多尺寸图标
│   └── src/
│       ├── Program.cs                         # 单实例、CLI(--probe/--self-check/--fix-firewall/--fix-network)
│       ├── Core/
│       │   ├── BridgeEngine.cs                # 桥接状态机、HTTP/SSE 路由、双向选中与传输取消
│       │   ├── AppConfig.cs                   # 配置持久化(%AppData%/PicoSpatialFileLink/config.json)
│       │   ├── Models.cs                      # 数据模型与核心接口(Core 与 UI 解耦)
│       │   └── NetworkHelper.cs               # 局域网 IP 筛选、文件校验、唯一路径
│       ├── Protocol/
│       │   ├── HttpBridgeServer.cs            # TcpListener 19765（冲突自动顺延 + 免管理员 URLACL）+ 15s SSE 心跳
│       │   ├── VrHttpClient.cs                # 向头显 19766 发 hello / 拉取缩略图与文件（支持中止）
│       │   └── UdpDiscovery.cs                # UDP 19767 自动发现头显唤醒
│       ├── Platform/
│       │   ├── ShellDragWatcher.cs            # 监听桌面/资源管理器选中、识别桌面与文件夹落点
│       │   ├── PicoDetector.cs                # PICO 互联进程/连接探测
│       │   └── SystemSetup.cs                 # 开机自启、防火墙规则、INetworkListManager 专用网修复
│       └── UI/
│           ├── SettingsForm.cs                # 控制中心（Per-Monitor DPI、自绘圆角控件、关于浮层）
│           ├── DragOverlayForm.cs             # 电脑底部待发送/进度浮条
│           └── TrayAppContext.cs              # 托盘图标与生命周期管理
├── mac/                                       # macOS 原生伴侣端（Swift 5.9+ / AppKit，Beta）
│   ├── Package.swift                          # SwiftPM 配置（macOS 12+，零外部依赖）
│   ├── build.sh                               # 一键构建 Universal .app (arm64 + x86_64) 与 zip
│   ├── Resources/Info.plist                   # LSUIElement、局域网与自动化权限声明
│   ├── Tests/protocol_selftest.py             # macOS CI 端到端协议与安全自测脚本
│   └── Sources/PicoSpatialFileLinkMac/
│       ├── main.swift                         # 单实例唤醒、CLI(--probe/--headless-test/--background)
│       ├── Core/                              # BridgeEngine / AppConfig / Models / NetworkHelper
│       ├── Protocol/                          # HttpBridgeServer / UdpDiscovery / VrHttpClient
│       ├── Platform/                          # FinderWatcher / SystemSetup / ImageThumb
│       └── UI/                                # SettingsWindowController / DragOverlayPanel / AppDelegate
└── vr/
    ├── build.ps1                              # Gradle 离线编译 -> vr/dist/PicoFileLink.apk
    └── app/src/main/
        ├── AndroidManifest.xml                # 空间窗口配置 + icon.3d.list / icon.sdf.list
        ├── assets/index.html                  # 空间文件管理完整 UI 与交互逻辑
        ├── res/                               # 3D 悬停图标(icon_3d_layer_0/1 + sdf_0/1)与圆形主图标
        └── java/io/github/picospatiallink/files/
            ├── LaunchActivity.kt              # 空间入口与权限恢复回调
            ├── FileLinkApplication.kt         # 单例服务协调(LocalServer/PcBridgeClient/UdpBeacon)
            ├── FileLinkScreen.kt              # Compose 毛玻璃容器 + SpatialWebView + NativeBridge
            ├── FileRepository.java            # 文件分类、移动、重命名、删除、/sdcard/文件互通
            ├── PcBridgeClient.java            # SSE 断线重连、流式导入与即时取消
            ├── LocalServer.java               # 本地 19766 服务(缩略图/媒体预览/PC拉取)
            ├── MediaAutoWatcher.kt            # MediaStore + FileObserver 截图录屏自动刷新
            ├── ShortcutStore.kt               # 头显快捷位置持久化
            └── UdpDiscoveryBeacon.kt          # 前台每 2s 广播 UDP 19767
```

---

## 3. 通信协议速查（TCP 19765 / 19766 · UDP 19767）

- **发现与安全配对**：头显前台广播 UDP `19767` → PC 激活监听 TCP `19765`（占用时自动顺延至 `19765~19775`）→ PC 向头显 `19766/bridge/hello` 推送本机局域网 IP 与实际端口（不下发 token）→ 头显发起 `POST /api/pair/request`（携带持久化 `deviceId`），首次连接需在 PC 端弹窗点击「允许并记住」获取会话 `token` → 建立 `GET /api/events` SSE 长连接。
- **电脑 → 头显**：PC 通过 SSE 推送 `pc-drag-active` / `pc-drag-cancel`；头显确认后按索引流式下载 `GET /api/pc/file`（校验 `Content-Length` + 非覆盖原子落盘）并通知 `POST /api/pc/drag-complete`（或 `POST /api/pc/drag-cancel`）。
- **头显 → 电脑**：头显选中变化时带单调序号 `seq` 上报 `POST /api/vr/selection`、指针进出时上报 `POST /api/vr/pointer`；PC 在光标移到桌面或资源管理器文件夹后监听左键确认 / 右键与 `ESC` 取消（点击其他软件窗口不触发），确认后从头显 `19766/api/file` 流式拉取直写目标目录并推送 SSE `vr-export-progress` / `vr-drag-cancelled`；中途取消调用 `POST /api/vr/export-cancel`。
- **远程唤出电脑设置**：头显左下角点击已连接胶囊时调用鉴权接口 `POST /api/pc/open-settings`，立即在电脑鼠标所在屏幕上唤出设置窗口。

---

## 4. 编译与部署命令

```powershell
# 1. 编译 PC 端（使用 Windows 自带 .NET 4.8 csc.exe，无需安装 SDK）
powershell -ExecutionPolicy Bypass -File "pc\build.ps1"
# 产物：pc\dist\PICOSpacePro文件互传.exe

# 2. 编译 VR 端正式签名 Release APK（需本机配置 Android SDK 与 Gradle 8.10.2；自动生成本机签名密钥）
powershell -ExecutionPolicy Bypass -File "vr\build.ps1"
# 产物：vr\dist\PicoFileLink.apk

# 3. 编译 macOS 端（需在 macOS 12+ 安装 Xcode Command Line Tools；也支持 GitHub Actions 自动编译）
bash mac/build.sh
# 产物：mac/dist/PICOSpacePro文件互传.app 与 mac/dist/PICOSpaceProFileLink-macOS-Beta.zip

# 4. 安装到头显（USB 或局域网 Wi-Fi ADB 均可）
adb devices
adb -s <设备序列号或IP:5555> install -r "vr\dist\PicoFileLink.apk"
```

---

## 5. AI 二次开发必读约束

1. **PC 端为 C# 5.0 编译器**：`csc.exe`（.NET 4.8）不支持 C# 6+ 语法（禁用 `$"..."`、`?.`、`=>` 表达式体、`out var`、属性初始化器）。
2. **禁止 `HttpListener` 监听局域网**：必须保留 `TcpListener(IPAddress.Any, port)`，确保无需管理员权限即可启动。
3. **WinForms 多屏 DPI 规范**：`SettingsForm` 保持 `AutoScaleMode.None` + `WM_DPICHANGED` + 像素字号缩放；自绘控件与卡片内 `Label` 必须与父卡片 `CardBackColor` 一致，禁止透明 `Label` 防重绘拖影与黑框。
4. **VR 端毛玻璃、缩放与 WebView 规范**：
   - `AndroidManifest.xml` 使用官方 `resizetype=2` + `materialbackground=1`，`FileLinkApplication.kt` 使用与官方 `WelcomeSpace` 一致的 `Modifier.windowConstraints(width = 1280.dp, height = 760.dp)` 实现全局等比缩放（保留完整布局不遮挡），左侧栏底部「头显存储」与「已联动」状态固定常驻；不要在根容器或 `.vision-shell` 重复叠加外圈圆角裁切/描边以免出现双层重影。
   - WebView 通过 `shouldInterceptRequest` 同源托管 `https://appassets.picofilelink.local/index.html` 与 `/local/thumb`、`/local/pc-thumb`、`/local/media`（支持 `206 Range`），保持 `allowFileAccessFromFileURLs = false` / `allowUniversalAccessFromFileURLs = false`；禁止在 HTML 元素上使用原生 `title="..."` 属性。
5. **PICO 3D 悬停图标**：须同步维护 `icon_3d_layer_0/1.png`、`icon_3d_sdf_0/1.png`、`mipmap-xxxhdpi/ic_spatial_launcher.png` 与 `pc/assets/app.ico`。
