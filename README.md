# ASCliper

纯 C# (.NET 10) 实现的本地 AI 自动化 ASMR 音视频剪辑工具，**完全不依赖 Python 运行时**。

## 核心特性

- **两阶段「场景分析 → 自由多选试听 → 精准导出」业务模式**：
  - **第一步（AI 全片场景分析）**：一次扫描并切分出 21 类场景——涵盖 **ASMR 场景**（棉签掏耳、舔耳、唇音、低语/耳语、**娇喘/喘息**、刷麦、摩擦抓挠、道具敲击、揉纸沙沙、心跳、水声、轻笑等）与 **非 ASMR 场景**（聊天杂谈、大笑、喝水休息、呼气气流、背景音乐、突兀撞击、静音残留等），并支持 **识别严格程度（宽松 / 均衡 / 严格）与上下文语气预判**（吸气前兆、话语拖尾与密集聊天合并）。
  - **第二步（可视化时间轴、试听与自由导出）**：提供交互式场景时间轴色带、按类勾选 + 单段微调、点击任意色块或片段即可原生分段试听，无需重复跑 AI 模型即可多次导出不同剪辑版本，并自动生成同步时间戳节目单（`.txt / .csv / .json`）。
- **纯 C# (.NET 10) 全栈重构**：Avalonia UI 11 桌面端（原生文件/目录选择、拖放导入、语言确认弹窗、配置/历史记录持久化）、独立 `ASCliper.Worker` 子进程与 Windows Job Object 显存隔离回收、原生 HTTP Range 断点续传与 HF-Mirror 镜像下载器、DSP 特征提取与音视频包级处理全部采用 C# 实现。
- **全本地无 Python AI 模型推理**：
  - **语音识别与成片复核**：Whisper large-v3 / Whisper large-v3-turbo（`Whisper.net`）+ **Qwen3-ASR-1.7B + Qwen3-ForcedAligner-0.6B**（`ONNX Runtime` + `Microsoft.ML.Tokenizers` + `LibNMeCab`）
  - **声学与语义分析**：Silero VAD（ONNX）、AST AudioSet 527 类（ONNX，支持免下载复用旧版 AST 权重）、LAION CLAP 双塔（ONNX，支持静态 Prompt 向量缓存）
- **多显卡硬件加速**：
  - 优先支持 **NVIDIA CUDA**（ONNX Runtime CUDA 12 + Whisper.net CUDA 12 + FFmpeg NVENC）
  - 同时内置 **DirectML + Vulkan** 兼容通道（AMD / Intel / 核显或未安装 CUDA Toolkit 的 N 卡开箱即用），自动兜底 CPU
- **无损 / 单帧精确音视频导出**：基于 `FFmpeg.AutoGen` 的包级无损复制与逐包 SHA-256 核验、精确单帧切割重编码、流式采样级首尾/接缝淡化、FLAC / 32-bit Float WAV (RF64) / AAC 输出。

### 导出时的音频过渡与短段过滤

场景筛选支持单独选择口腔吸吮、吞咽、成人道具振动和成人道具摩擦。后两类按声音推测，无法据此确认物品用途。

再次打开同一素材会自动读取分析缓存。旧版时间轴上方可选「补跑 4 类」，仅对原有 ASMR 触发音（不含已确认的耳语）和待确认片段运行新增类别的 CLAP 匹配。已确认的聊天、饮水、音乐和其他干扰声保持不变。补跑不拆分片段，不重新转写或执行 AST 扫描。缺少分析轨时需从原素材重新提取。每 32 段保存一次进度，停止后可继续。补充结果写在原缓存旁的 `scene-supplement.json`，保留 `scene-analysis.json`。需要改变语言、识别严格度或重新划分场景时，可在参数抽屉中选择「完整重新分析」。

场景标签、快捷组合和手动保留或剪除的片段会按素材自动保存到 `data/cache/<素材指纹>/scene-selection.json`。下次打开同一素材时自动恢复，切换素材或正常退出前会保存最后一次操作。补跑或完整重分析后，类别选择继续生效，逐段选择只应用于编号和起止时间均匹配的片段。导出清理临时文件时会保留勾选记录。

命令行使用 `ascliper analyze <素材路径> --supplement [--cache 缓存根目录]`。未找到匹配缓存时会停止，不会自动转为全片分析。

未保留背景音乐时，导出会对音乐前后 30 秒内、不超过 12 秒的独立 ASMR 片段做局部声学复查。手动强制包含的片段和「精准原界」跳过此项检查。缺少 AST 模型时沿用缓存并记录提示。

在工作台底部打开导出设置即可调整，无需重新分析场景。默认开启「自适应音频过渡」，按实际切口前后各 180 毫秒的电平差调整淡化。相近时约 18 毫秒，差异明显时较响一侧最长 300 毫秒。过渡不缩短成片，开启时音频会重新编码，无损快切仍保留原视频包。

「最短片段」默认 3 秒。独立短段、连续碎片和长段两端的碎片会被剔除。两段长动作之间连续的短标签保留原声，避免新增切口。若至少八成有声帧以高频或低频为主，短段筛选阈值提高到 1.5 倍。压缩静音和对齐视频关键帧后还会再次检查。工作台按时长预估，最终以导出的剪辑对照表为准。

将「最短片段」设为 0 可关闭这项过滤。「精准原界」也跳过该过滤。命令行导出支持 `--min-clip 3` 和 `--no-join-fade`。

## 技术文档

详见完整架构与技术方案：[docs/TECHNICAL_DESIGN.md](docs/TECHNICAL_DESIGN.md)

## 快速构建与测试

要求：安装 [.NET 10 SDK](https://dotnet.microsoft.com/)（Windows x64）。

```powershell
dotnet restore ASCliper.slnx
dotnet build ASCliper.slnx
dotnet test ASCliper.slnx
```

运行 CLI 诊断、场景清单与端到端命令：

```powershell
dotnet run --project src/ASCliper.Cli -- doctor
dotnet run --project src/ASCliper.Cli -- scenes
dotnet run --project src/ASCliper.Cli -- verify-ast <ast-model-dir>
dotnet run --project src/ASCliper.Cli -- analyze <input-media> --strictness balanced --out scene-analysis.json
dotnet run --project src/ASCliper.Cli -- export scene-analysis.json --out ./output --keep EarCleaning,EarLicking,BreathMoan
```

启动 Avalonia 桌面应用：

```powershell
dotnet run --project src/ASCliper.App
```

## 绿色便携版打包发布

### GitHub Actions 手动发布 Full 版

打开 [Full Windows Release](https://github.com/0xddy/ASCliper/actions/workflows/full-release.yml)，选择 **Run workflow**，保留默认分支 `main` 并运行。每次运行使用所选分支触发时的提交，普通推送不会发布。重新运行旧任务仍会使用旧提交，编译最新代码请从工作流页面发起新运行。

工作流构建一个 Windows x64 Native AOT 程序 ZIP，包含桌面应用、Worker、CLI、FFmpeg、CPU 和 GPU 推理运行库。模型可在应用的「模型」页面下载或导入。每个 Release 的标签采用 `full-运行编号.尝试编号`，ZIP 的 SHA-256 随发布说明提供。

首次从旧版升级时，关闭旧程序，将 ZIP 解压到原程序目录。之后进入「设置 → 软件更新」可检查并一键安装新版。启动时会检查更新，可勾选「启动时空闲则自动升级并重启」。更新包通过 SHA-256 校验后替换程序文件，保留个人设置、分析缓存和模型。私有仓库需要有此仓库 Contents 读取权限的 GitHub 令牌。在设置中保存后由 Windows 按用户加密，也可通过环境变量 `ASCLIPER_GITHUB_TOKEN` 提供。

本地生成程序 ZIP 需安装 .NET 10 SDK、Visual Studio C++ 桌面开发工具链、Windows SDK 和 PowerShell 7.2+。运行 `pwsh -File ./scripts/New-FullRelease.ps1`，输出位于 `dist/releases/`。

### 其他打包选项

使用内置 PowerShell 脚本 [scripts/Publish-Portable.ps1](scripts/Publish-Portable.ps1) 一键构建免 Python 绿色便携版（输出目录自动写入 `PORTABLE.txt`，偏好设置与缓存保存在同目录 `data/config/` 与 `data/cache/`）：

```powershell
# 1. 完整加速版（CUDA 12 + DirectML + Vulkan + CPU，可附带 FFmpeg 与 CUDA 12 侧载运行库）
powershell -ExecutionPolicy Bypass -File .\scripts\Publish-Portable.ps1 `
    -Edition Full -SelfContained -CreateZip `
    -FfmpegPath "path\to\ffmpeg.exe"

# 2. 精简通用版（DirectML + Vulkan + CPU，自动剔除 CUDA 原生大体积库，体积缩减约 80%）
powershell -ExecutionPolicy Bypass -File .\scripts\Publish-Portable.ps1 `
    -Edition Universal -SelfContained -CreateZip `
    -FfmpegPath "path\to\ffmpeg.exe"
```
