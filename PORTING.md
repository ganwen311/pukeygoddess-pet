# 移植说明（WPF → Avalonia，新增 macOS 支持）

上游项目：`NagasakiS0y0/pukeygoddess-pet` v1.3.0（.NET 10 + WPF，6270 行 C#）
移植目标：**同一套源码同时跑 Windows 和 macOS**

---

## 1. 技术路线：为什么是 Avalonia

原项目是 **WPF**。WPF 是 Windows 独占技术（依赖 `user32/dwmapi`、`DirectX`、WPF 合成器），
在 macOS 上没有任何可用的运行时——**不存在“编译一下就能跑”的路径**，只能换 UI 框架重写渲染与窗口层。

| 候选方案 | 结论 |
| --- | --- |
| **Avalonia 11** ✅ | XAML 方言最接近 WPF，`DrawingContext`、`Geometry`、`Transparent Window`、`TrayIcon` 都有对应物，一套源码双平台 |
| .NET MAUI | macOS 走 Catalyst，透明置顶 + 逐帧渲染控制力弱，桌面宠物不合适 |
| Electron / Tauri | 等于整个 UI 重写，且透明穿透窗口更难做 |
| 保留 WPF + Wine | 依赖用户装 Wine，性能与稳定性都不可接受 |

选中 Avalonia 的关键收益：**业务逻辑几乎零改动**。原项目的爬行/几何/物理/状态机/BPM 算法本来就不依赖 UI 框架。

---

## 2. 架构：平台抽象层

原代码直接 `new DesktopWindowScanner()` / `new AudioSessionFilter` / `Registry.CurrentUser`。
移植后这些全部收敛到 `Platform/Abstractions.cs` 的 6 个接口，`PetController` 只认接口：

```
PetController  ──►  IDesktopWindowScanner   窗口轮廓扫描
               ──►  IAudioSessionFilter      进程级音频会话
               ──►  IBeatSyncEngine          BPM/锁拍
               ──►  IMonitor                 显示器/工作区（替代 WinForms Screen）
AppSettings    ──►  IAutostart               开机自启
PetWindow      ──►  IWindowPlatform          置顶/穿透/移动缩放/取光标
```

`PlatformFactory.Current` 在启动时按 `OperatingSystem.IsMacOS()` 选实现：

| 接口 | Windows 实现 | macOS 实现 |
| --- | --- | --- |
| `IDesktopWindowScanner` | `EnumWindows` + `DwmGetWindowAttribute(DWMWA_EXTENDED_FRAME_BOUNDS)` | `CGWindowListCopyWindowInfo` + `CFDictionary` 解析 |
| `IMonitor` | `EnumDisplayMonitors` + `GetMonitorInfoW` + `GetDpiForMonitor` | `CGGetActiveDisplayList` + `CGDisplayBounds` |
| `IAudioSessionFilter` | WASAPI `IAudioSessionManager2`（原样复用） | `AudioObjectGetPropertyData(kAudioDevicePropertyDeviceIsRunningSomewhere)` |
| `IBeatSyncEngine` | WASAPI Loopback + FFT + PLL（原样复用） | 空实现（见第 6 节） |
| `IAutostart` | `HKCU\...\Run` | `~/Library/LaunchAgents/*.plist` |
| `IWindowPlatform` | `WS_EX_TRANSPARENT` / `SetWindowPos` | `setIgnoresMouseEvents:` / `setCollectionBehavior:` / `CGEventGetLocation` |

---

## 3. 文件映射

### 3.1 原样复用（约 4000 行，逻辑完全没动）

| 原文件 | 行数 | 改动 |
| --- | --- | --- |
| `Core/PetController.cs` | 1539 | 仅 6 处：`DesktopWindowScanner`→接口、`Screen`→`IMonitor`、去掉 WinForms |
| `Native/BeatSyncEngine.cs` | 835 | **零改动**（WASAPI + FFT + 直方图 + PLL 全部保留） |
| `Geometry/ContourBuilder.cs` | 534 | 零改动 |
| `Native/AudioSessionFilter.cs` | 398 | 零改动 |
| `Geometry/ContourModels.cs` | 164 | 零改动（`PixelRect/TrackedWindow/BoundaryLoop` 纯几何） |
| `Core/WindowMotionTracker.cs` | 206 | 零改动 |
| `Native/AudioActivityDetector.cs` | 185 | 零改动 |
| `Native/Win32Api.cs` | 165 | 零改动（挪到 `Platform/Windows/`） |

### 3.2 重写（UI 层 + 平台层）

| 原文件 | 新文件 | 说明 |
| --- | --- | --- |
| `App.xaml.cs` | `App.axaml.cs` | 单实例 Mutex、装配、生命周期 |
| `UI/PetWindow.xaml(.cs)` | `UI/PetWindow.cs` | 透明置顶窗改由 Avalonia 承载；`CompositionTarget.Rendering` → `RequestAnimationFrame`；`SetWindowPos` → `IWindowPlatform` |
| `UI/PetCanvas.cs` | `UI/PetCanvas.cs` | `PushClip(Geometry)`→`PushGeometryClip`，`dc.Pop()`→`PushedState.Dispose()`，`BitmapSource`→`Bitmap/IImage`，并新增 `ICustomHitTest` |
| `UI/TrayManager.cs` | `UI/TrayManager.cs` | WinForms `NotifyIcon`+`ContextMenuStrip` → Avalonia `TrayIcon`+`NativeMenu`+`ContextMenu` |
| `UI/SettingsWindow.xaml(.cs)` | `UI/SettingsWindow.cs` | 461 行 XAML 改为代码构建（保留全部 20 项设置与 BPM/杯数实时读数） |
| `UI/DarkPinkMenuRenderer.cs` | （合并进 TrayManager） | 自绘菜单渲染在 Avalonia 下无对应物，改用 Fluent 主题 + 深色卡片 |
| `UI/LiveCaptureWindow.cs` | **未移植** | 见第 6 节 |
| `Core/ClipLibrary.cs` | 同路径 | `BitmapImage`→`Bitmap`，`pack://`→`avares://` |
| `Core/AppSettings.cs` | 同路径 | 注册表自启 → `IAutostart`，配置目录走平台 |
| `Native/DesktopWindowScanner.cs` | `Platform/Windows/WindowsWindowScanner.cs` | 去掉 WinForms `Screen`，改用自写显示器枚举 |

### 3.3 新增（macOS 原生层）

| 文件 | 内容 |
| --- | --- |
| `Platform/Mac/MacInterop.cs` | `libobjc` 消息发送、CoreFoundation（CFArray/CFDictionary/CFString/CFNumber）、CoreGraphics（窗口/显示器/鼠标）、CoreAudio HAL、`dlsym` 取 `kCGWindow*` 常量 |
| `Platform/Mac/MacWindowScanner.cs` | `CGWindowListCopyWindowInfo` 扫描：`layer==0`、alpha>0、排除自身 PID、尺寸/相交过滤、全屏检测 |
| `Platform/Mac/MacServices.cs` | `setIgnoresMouseEvents:` 穿透、`setCollectionBehavior:`(CanJoinAllSpaces\|Stationary\|IgnoresCycle\|FullScreenAuxiliary)、`setLevel:` 浮层、`CGEventGetLocation` 取光标、LaunchAgent 自启、CoreAudio 播放探测 |
| `Platform/Mac/MacLoopbackCapture.cs` | `AudioDeviceIOProc` 实时回调抓取默认输出设备输入侧 PCM，喂给共享 DSP（macOS BPM 踩点的采集端） |
| `Platform/Windows/WindowsMonitor.cs` | 纯 Win32 显示器枚举（跨平台 TFM 不能引用 WinForms） |

---

## 4. 平台能力矩阵

| 功能 | Windows | macOS | 备注 |
| --- | --- | --- | --- |
| 多窗口轮廓贴边爬行 | ✅ | ✅ | macOS 用 `CGWindowList`，坐标同为“左上原点”点坐标 |
| 转角优化 / 窄缝封堵 / 蠕动 | ✅ | ✅ | 纯几何，与平台无关 |
| 拖拽 / 惯性甩出 / 掉落晕眩 | ✅ | ✅ | 需要 `IWindowPlatform.GetCursorPosition` |
| 定时想喝酒 / 三阶段共饮 | ✅ | ✅ | 纯逻辑 |
| 音乐律动（检测到有声音就跳舞） | ✅ 进程级精确 | ⚠️ 仅判断“默认输出设备是否在出声” | 见第 6 节 |
| BPM 踩点 | ✅ WASAPI Loopback | ⚠️ 已实现，但需要把输出设备设为回环虚拟声卡 | 见第 6 节 |
| 系统托盘 / 菜单栏图标 | ✅ | ✅ | macOS 显示在菜单栏 |
| 右键快捷菜单 | ✅ | ✅ | |
| 设置面板（20 项） | ✅ | ✅ | |
| 开机自启 | ✅ 注册表 | ✅ LaunchAgent | |
| 全屏游戏/视频自动隐藏 | ✅ DWM 判定较准 | ⚠️ 近似（窗口铺满屏幕即判定） | |
| 直播透明镜像窗 | ❌ 未移植 | ❌ | 见第 6 节 |
| 逐像素 alpha 鼠标穿透 | ✅ alpha 采样驱动 | ✅ 同一套逻辑 | 见第 6 节 |

---

## 5. 构建与运行

### macOS

```bash
# 需要 .NET 10 SDK
dotnet run --project FxePet/FxePet.csproj

# 打包成 .app
dotnet publish FxePet/FxePet.csproj -c Release -r osx-arm64 --self-contained true -o publish
mkdir -p dist/pukeygoddess-pet.app/Contents/MacOS
cp -R publish/* dist/pukeygoddess-pet.app/Contents/MacOS/
# Info.plist 见 .github/workflows/build.yml（LSUIElement=true 表示不在 Dock 显示）
codesign --force --deep --sign - dist/pukeygoddess-pet.app
open dist/pukeygoddess-pet.app
```

**你不需要有 Mac**：仓库里的 `.github/workflows/build.yml` 会在 GitHub 的 `macos-14` runner 上
自动产出 `pukeygoddess-pet-osx-arm64.dmg` 和 `pukeygoddess-pet-osx-x64.dmg`（Intel + Apple Silicon 双架构）。
推送到 GitHub 后在 Actions 里下载 artifact 即可。

首次打开会被 Gatekeeper 拦（ad-hoc 签名），到 **系统设置 → 隐私与安全性 → 仍要打开** 放行一次。

### Windows

```powershell
dotnet build FxePet/FxePet.csproj -c Release
dotnet publish FxePet/FxePet.csproj -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -o dist
```

### 调试开关

```
FXEPET_DEBUG=1      # 输出 fxepet_debug.log（tick/坐标/渲染/异常）
FXEPET_DEBUG_BG=1   # 窗口填充品红底色，用于确认窗口位置与可见性
```

---

## 6. 已知差距（如实说明）

1. **macOS 的 BPM 踩点需要用户配置回环虚拟声卡**。macOS 没有 WASAPI Loopback 的等价物，所以做法是：
   - **DSP 部分完全复用**：`BeatSyncEngine` 增加了 `BeatSyncEngine(startCapture: false)` 构造 +
     `FeedExternalSamples(float[], int)` 入口，FFT / 频谱通量 / BPM 直方图 / PLL **一行没改**；
   - **采集部分换成 CoreAudio**：`Platform/Mac/MacLoopbackCapture.cs` 用
     `AudioDeviceCreateIOProcID` 在**默认输出设备的输入侧**（input scope）挂实时回调，
     解析 `AudioBufferList`（float32 交错）→ 混单声道 → 喂给 DSP；
   - 前提是默认输出设备必须是**回环驱动**（BlackHole / Loopback / Soundflower，
     或包含它们的 Aggregate Device / Multi-Output Device）。普通扬声器没有输入流，
   `Start()` 返回 false，引擎保持 inactive —— 此时**能跳舞、不能踩点**。
   
   没有采用 macOS 14.2+ 的 Core Audio Process Tap，是因为它需要 `CATapDescription` 这类纯 ObjC
   对象的构造与 CPU 侧 IOProc 挂载，没有真机调试无法保证正确性；回环设备这条路可验证、可回退。

2. **逐像素 alpha 穿透已实现，但机制与 WPF 不同**。WPF 用 `UpdateLayeredWindow` 的分层窗口，
   系统天然按像素 alpha 决定穿透；Avalonia 的窗口没有这个能力（`ICustomHitTest` 只影响视觉树内部，
   窗口本身照样收到点击——这一点是实测踩出来的）。移植版改为：**每帧用 `GetCursorPos` 取光标，
   反变换到精灵像素空间采样 alpha，再据结果切换 `WS_EX_TRANSPARENT` / `setIgnoresMouseEvents:`**。
   实测日志：
   ```
   [through] opaque=False cursor=(1758,1034)   ← 透明区，让点击穿透
   [through] opaque=True  cursor=(2328,1488)   ← 压到人物身上，恢复可点击
   ```

3. **直播镜像窗（`LiveCaptureWindow`）未移植**。它是给 OBS 的 WGC 窗口采集用的，
   macOS 上 OBS 走的是窗口捕获 + 系统权限，机制不同，需要单独设计。

4. **菜单栏/程序坞留白是近似值**。macOS 的工作区按“主屏顶部内缩 25pt”估算（`MenuBarInsetPoints`），
   没有走 `NSScreen.visibleFrame`，所以程序坞在左右两侧时，贴边位置会偏一点。

5. **没有在任何真实 Mac 上跑过**。全部 macOS 代码只经过**编译验证**（`dotnet build` 通过，
   P/Invoke 声明合法），运行时行为未验证。第一次在 Mac 上跑，最可能需要调的是：
   Retina 下的坐标缩放（`MoveResize` 里 Position/Width 的单位）、`setLevel:` 的层级值、
   `CFRelease` 的引用计数平衡。

---

## 7. Windows 侧实测验证

移植后 Windows 路径**已在真机跑通**（不是“编译通过”而已）：

```
[main] start debug=1 rid=win-x64
opened: overlay configured
opened: ticking started, hwnd=0x340020 size=220x220
tick#61  visible=True state=Startup      anchor=(443,1528) rw=96  rh=130 work=(0,0,2560,1528) pos=277,1362 scaling=1.50
tick#121 visible=True state=MusicDancing anchor=(447,1528) rw=192 rh=126 clip=shake_1 frame=1
[render] bounds=221x221 clip=startup frame=0 rw=96 rh=130
```

- 显示器枚举正确（2560×1600，工作区 1528 高，含 1.5× DPI）
- 渲染循环按帧推进，状态机从 `Startup` 自然过渡到 `MusicDancing`
- 精灵绘制正常（`window_transparent.png` 为抓取的窗口内容，透明底 + 人物动画帧）
- Release 构建 + win-x64 自包含单文件发布成功（48.6 MB）

> 注意：窗口带 `WS_EX_NOREDIRECTIONBITMAP`（DWM 硬件合成），**普通截图工具抓不到它**，
> 截图显示“空的”属于工具限制而非渲染失败，必须用 `PrintWindow` 才能取到内容。

---

## 8. 后续建议

1. 在 Mac 上跑一遍 `FXEPET_DEBUG=1`，按第 6 节第 5 条依次校准坐标/层级。
2. 用 Core Audio Tap 实现 macOS BPM（或先做 BlackHole 可选后端）。
3. `PetCanvas.HitTest` 换成真正的 alpha 采样。
4. 把 `SettingsWindow` 的代码构建迁回 AXAML，便于社区改皮肤。
