# 第三方组件与许可声明（2026-12-22）

BiliDesk 本身以 **GPL-3.0** 发布（见仓库根目录 `LICENSE`）。运行期随程序分发的原生播放组件如下：

## Flyleaf / FlyleafLib

- **组件**：`FlyleafLib`（基于 Flyleaf v3.12.10 的源码子模块 `third_party/Flyleaf`，分支 `bilidesk-v3.12.10`，具体提交见主仓子模块指针）
- **来源**：
  - 上游：`https://github.com/SuRGeoNix/Flyleaf`
  - BiliDesk 维护 fork：`https://github.com/LingHsvan/Flyleaf`（分支 `bilidesk-v3.12.10`，包含外部主时钟同步、原始音频包分流背压、HDR/HLG 渲染与并发稳定性修复）
- **依赖绑定**：`Flyleaf.FFmpeg.ABI`（9.0.0）与 `Vortice.*`（3.8.3 / `Vortice.Mathematics` 2.1.1），均通过 NuGet 引用。
- **许可**：**LGPL-3.0-or-later**（许可全文随构建/发布复制到输出目录 `Licenses/Flyleaf-LGPL-3.0.txt`，源文件见 `third_party/Flyleaf/LICENSE.txt`）。与 BiliDesk 的 GPL-3.0 兼容。

## FFmpeg

- **组件**：FFmpeg Windows x64 LGPL 共享动态库（7 个核心库：`avcodec*.dll`、`avformat*.dll`、`avutil*.dll`、`swresample*.dll`、`swscale*.dll`、`avfilter*.dll`、`avdevice*.dll`，具体主版本号随 `Flyleaf.FFmpeg.ABI` 及 `scripts/Download-FFmpeg.ps1` 拉取的构建同步）
- **来源**：`https://github.com/SuRGeoNix/FFmpeg` release tag `flyleaf-20261122`（commit `53b08558ea`），
  asset `ffmpeg-flyleaf-53b08558ea-win64-lgpl-shared.zip`
  （39,179,065 字节，SHA-256 `1AE79CBE67C969CB0BC8547DE2DF22DE023BC7727A67A176BA1D65B851CDE826`）
- **许可**：**LGPL-3.0** 共享构建（解压后的许可文本随 `scripts/Download-FFmpeg.ps1` 落盘至 `BiliDesk/FFmpeg/win-x64/LICENSE.txt`）。与 BiliDesk 的 GPL-3.0 兼容。
- **源码获取**：
  - Flyleaf 定制构建仓库：`https://github.com/SuRGeoNix/FFmpeg`（tag `flyleaf-20261122` / commit `53b08558ea`）
  - FFmpeg 上游：`https://ffmpeg.org/download.html`（源码仓库 `https://git.ffmpeg.org/ffmpeg.git`）
- **分发要求**：随 BiliDesk 安装包/便携版分发 Flyleaf 与 FFmpeg 动态库时，必须保留对应版权与
  许可文本，并提供对应源码的获取方式（可附本文件与上游/fork 链接）。`发布.ps1` 会把本文件
  （改名 `THIRD-PARTY-NOTICES.md`）与仓库 `LICENSE` 一并放进三套产物；`BiliDesk/BiliDesk.csproj`
  会在构建与发布时把 `Licenses/Flyleaf-LGPL-3.0.txt` 与 `FFmpeg/win-x64/*.dll` 复制到输出目录。
  本仓库不提交原生 FFmpeg DLL 本体（构建/发布前请运行 `scripts/Download-FFmpeg.ps1` 拉取并校验 SHA-256）。

## 字体（内置界面字体，`EmbedFonts=true` 时随包）

- 抖音美好体 / HarmonyOS Sans SC：许可见 `BiliDesk/Assets/Fonts/**/LICENSE*`。
- 精简便携版（`-p:EmbedFonts=false`）不嵌入字体，回落到系统字体。

## .NET / WPF / WebView2

- .NET 10 Desktop Runtime：MIT；WebView2：Microsoft 许可条款（由各自 NuGet 包/运行时提供）。
