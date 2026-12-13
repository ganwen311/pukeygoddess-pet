# pukeygoddess-pet（跨平台移植版）

《酒鬼女神的酒诡》樊醺儿贴边爬行桌面宠物 —— **Avalonia 跨平台移植版**。

上游原版是 .NET 10 + **WPF**（Windows 独占）。本仓库是移植版本：**同一套源码同时支持 Windows 与 macOS**。

| | 状态 |
| --- | --- |
| Windows | ✅ 已实机运行验证（渲染 / 爬行 / 状态机 / 托盘 / 设置） |
| macOS | 🟡 代码与打包链已完成，**未在真机验证**（本人无 Mac） |

> 详细的移植过程、架构、文件映射与已知差距见 **[PORTING.md](./PORTING.md)**。

---

## 快速开始

```bash
# 需要 .NET 10 SDK
dotnet run --project FxePet/FxePet.csproj
```

macOS 打包（不需要有 Mac，交给 GitHub Actions）：

```bash
git push                     # 推送后到 Actions 下载 pukeygoddess-pet-osx-arm64.dmg
```

或本地：

```bash
dotnet publish FxePet/FxePet.csproj -c Release -r osx-arm64 --self-contained true -o publish
```

---

## 与原版的差异

**保留的**：多窗口轮廓贴边爬行、转角优化、窄缝封堵、！？区区？！蠕动、拖拽惯性甩出、
掉落晕眩、定时想喝酒与三阶段共饮、鼠标穿透、全屏自动隐藏、开机自启、托盘菜单、20 项设置。

**未完成的**（详见 PORTING.md 第 6 节）：

- macOS 的 **BPM 踩点需要回环虚拟声卡**：DSP 与 Windows 完全共用，采集端用 CoreAudio IOProc
  读默认输出设备的输入侧，因此必须把输出设成 BlackHole / Loopback 这类回环驱动；
  用普通扬声器时**能跳舞、不能踩拍**。
- **直播透明镜像窗**（原 `LiveCaptureWindow`）未移植。
- macOS 的工作区留白按“主屏顶部内缩 25pt”估算，未走 `NSScreen.visibleFrame`。
- macOS 侧代码**未经真机运行验证**（仅编译通过）。

---

## 调试

```bash
FXEPET_DEBUG=1      # fxepet_debug.log：tick、坐标、渲染、异常
FXEPET_DEBUG_BG=1   # 窗口填充品红，确认窗口位置/可见性
```

---

## 协议

源代码沿用上游 **MIT License**。
角色素材（樊醺儿）版权归《酒鬼女神的酒诡》原作者所有，本项目仅作非商业同人交流，详见上游 README。
