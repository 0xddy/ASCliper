# ASCliper

**本地 AI 自动剪辑 ASMR 音视频工具** — 全程离线运行、免装 Python，Windows 绿色解压即用。

面对动辄几小时的 ASMR 录播或音视频素材，ASCliper 会先用本地 AI 一次性识别全片的声音场景，帮你将**掏耳、舔耳、低语**等触发音与**聊天、喝水、音乐、噪音**清晰分开；随后你只需在波形时间轴上试听、勾选想保留的内容，即可一键无损或逐帧导出成片，并同步生成带时间戳的节目单。

## 为什么好用

- **开箱即用，全程离线**：纯 C# (.NET 10) 编写，不依赖 Python；便携版已内置 FFmpeg 与加速运行库，所有分析与剪辑均在本地完成，不上传任何素材。
- **一次分析，多次导出**：AI 扫描结果与你的勾选记录按素材自动缓存，下次打开秒恢复；无需重跑模型，即可反复改选并导出不同主题版本（如“纯掏耳版”“纯低语助眠版”）。
- **细粒度场景识别**：内置 **38 类** ASMR 与直播干扰场景，支持波形可视化试听、一键快捷配方和单段微调。
- **全显卡自动加速**：优先使用 NVIDIA CUDA，AMD / Intel 显卡（或未装 CUDA 的 N 卡）自动走 DirectML + Vulkan，无独显自动回退 CPU。

---

## 快速上手（3 步出片）

### 第 1 步：下载并启动

1. 前往 [GitHub Releases](https://github.com/0xddy/ASCliper/releases) 下载最新 Windows x64 便携包（`ASCliper-full-win-x64-native.zip`）。
2. 解压到任意目录，双击运行 `ASCliper.App.exe`。

### 第 2 步：补齐离线模型（仅首次需要）

1. 打开软件顶部的 **「模型」** 页面。
2. 国内网络建议将下载线路切换为 **「国内加速镜像」**（HF-Mirror；如需代理，可在 **「设置 → 网络与代理」** 中配置）。
3. 点击右上角 **「一键补齐缺失模型」**，等待自动下载完成（支持断点续传；若本地已有旧版 AST 权重，也可通过目录右侧 `…` 菜单直接导入）。

### 第 3 步：导入素材、筛选并导出

1. 在 **「剪辑」** 页面拖入音视频文件（支持 `MP4 / MKV / MOV / FLAC / WAV / M4A / MP3` 等，或按 `Ctrl+O` 选择）。
2. 选择识别严格度（默认 **「均衡」**，推荐），点击开始场景分析。
3. 分析完成后，在时间轴和场景标签中自由筛选：
   - **一键配方**：支持「仅留 ASMR」「掏耳 + 舔耳」「耳语 + 心跳」「仅留杂谈」等快捷组合。
   - **试听微调**：点击波形色块或片段即可原生试听，随时单独保留或剪除任意片段。
4. 在底部选择输出方式（跟随原素材 / 仅音频 / 保留视频、无损快切 / 逐帧精切、音频格式），点击 **「导出选中成片」** 即可完成，同时可自动生成 `.txt / .csv / .json` 时间戳节目单。

---

## 支持识别哪些声音场景？

ASCliper 内置 **38 类**场景标签。默认保留 24 类 ASMR 触发音，其余 13 类非 ASMR 场景和 1 类待复听片段可手动勾选。

| 分组 | 包含场景 |
| --- | --- |
| **耳部触发** | 掏耳、舔耳、吹耳、揉耳按摩 |
| **口腔与近麦人声** | 口腔吸吮、唇舌轻响、亲吻声、吞咽声、咀嚼声、耳语、喘息与轻声呻吟、轻笑 |
| **道具与材质** | 道具振动、湿润摩擦与挤压、轻搓与抓挠、刷麦、道具敲击、揉纸与搓袋、书写与翻页、剪发与梳头 |
| **水声及其他触发** | 滴水与流水、喷雾与气泡、心跳、混合 ASMR |
| **说话与日常活动** | 聊天杂谈、唱歌与哼唱、大笑与惊呼、咳嗽与喷嚏、喝水休息、抽吸与长吐气 |
| **环境与干扰** | 礼物与通知音、挪椅与调麦、键盘鼠标声、背景音乐、掉落与撞击、风扇空调声、长静音与底噪 |
| **待人工判断** | 待复听 |

「湿润摩擦与挤压」指软质道具往复滑动或挤压时的声音，例如涂抹芦荟胶后的黏湿摩擦声。「口腔吸吮」指吸附和松开时的唇音，「滴水与流水」指液体本身的声音。标签描述录音中的声音特征。

---

## 常用功能与导出细节

### 识别严格度与语气预判

- **宽松**：优先保留细微触发音与短片段，适合触发音轻柔、对话很少的素材。
- **均衡（推荐）**：开启「上下文语气预判」，自动避开说话前的吸气和句尾拖尾，在低音量谷值平滑收切。
- **严格**：提高 ASMR 确认门槛并合并密集杂谈，追求最干净的纯 ASMR 听感。

### 导出设置（随时可调，无需重新分析）

在工作台底部展开导出设置，即可调整以下选项：

- **视频与音频格式**：
  - 支持 **无损快切**（原编码直接复制，速度极快）与 **逐帧精切**（单帧精准重编码）。
  - 音频支持 **保持原格式**、**FLAC 无损**、**32-bit Float WAV (RF64)**、**AAC**。
- **自适应音频过渡**（默认开启）：
  - 根据切口前后各 180ms 的音量差自动决定淡化时长（音量相近约 18ms，差异明显时较响一侧最长 300ms），避免突兀跳切且**不缩短成片时长**。
  - 立体声片段在详情中显示明显的「偏左耳」或「偏右耳」。切口从一侧转到另一侧时，两侧各自淡化，声像完全反转时最长各 120ms，保留原声道。已有分析缓存可直接使用接缝淡化，重新分析后可看到片段声像标记。
  - 开启时仅音频重新编码，「无损快切」仍保留原视频画面不重编码。
- **最短片段过滤**（默认 `3` 秒）：
  - 自动过滤孤立短段、连续碎片和长段边缘的零碎片段；高频或低频占主导（≥80% 有声帧）的短段阈值自动提高到 1.5 倍；压缩静音与对齐关键帧后会再次检查。
  - 夹在两段长动作之间的连续短标签会保留原声，避免平白多出切口。
  - 将「最短片段」设为 `0` 或把切点过渡切为 **「精准原界」** 可关闭过滤。
- **背景音乐边缘复查 & 残留人声复核**：
  - 未勾选「背景音乐」时，导出会自动对音乐前后 30 秒内不超过 12 秒的零散 ASMR 片段做局部声学复查（手动强制包含的片段与「精准原界」跳过）。
  - 未勾选「聊天杂谈」且开启复核时，导出会自动复检成片，尽量避免漏网说话声。

### 缓存恢复与旧缓存「补跑 4 类」

- **自动记住勾选**：每个素材的场景标签、快捷组合和单段保留/剪除记录都会自动保存在 `data/cache/<素材指纹>/scene-selection.json`，切换素材、退出程序或导出清理临时文件均不会丢失。
- **旧缓存快速补跑**：打开旧版分析缓存时，时间轴上方会显示 **「补跑 4 类」** 按钮，仅对原有 ASMR 片段（不含已确认的耳语）和待复听片段补充识别「口腔吸吮、吞咽声、道具振动、湿润摩擦与挤压」，不拆分原片段、不重跑语音转写与 AST 扫描。每 32 段自动保存进度，中途停止可继续；结果写入同目录 `scene-supplement.json`（保留原 `scene-analysis.json`）。
- 如需更改语言、识别严格度或重新切分时间轴，可在时间轴右上方的参数抽屉中点击 **「完整重新分析」**。

---

## 显卡加速与本地模型

### 硬件加速（自动选择，无需手动配置）

| 硬件环境 | 加速通道 | 说明 |
| --- | --- | --- |
| **NVIDIA 显卡** | CUDA 12 + NVENC | 速度最快，需要兼容的显卡驱动、CUDA 12 与 cuDNN 9 环境 |
| **AMD / Intel 显卡**（或未装 CUDA 的 N 卡） | DirectML + Vulkan | 开箱即用，免装 CUDA Toolkit |
| **无独立显卡** | CPU | 自动兜底运行 |

### 内置模型清单

所有模型均可在软件 **「模型」** 页一键下载：

| 模型 | 用途 | 约占空间 | 说明 |
| --- | --- | --- | --- |
| **Silero VAD** | 语音活动检测 | ~2 MB | 默认必需 |
| **AST AudioSet** | 527 类声学事件识别 | ~331 MB | 默认必需，支持导入本地已有权重 |
| **LAION CLAP** | 声音语义细分类 | ~590 MB | 默认必需 |
| **Whisper large-v3** | 语音识别与成片复核 | ~2.9 GB | 默认语音模型，准确度高 |
| **Whisper large-v3-turbo** | 语音识别（轻量加速版） | ~1.5 GB | 可选，速度更快 |
| **Qwen3-ASR-1.7B + ForcedAligner-0.6B** | 中文/多语语音识别与对齐 | ~2.9 GB | 可选，切换为 Qwen3-ASR 时需要 |

---

## 软件更新

- **应用内一键升级**：进入 **「设置 → 软件更新」**，检测到新版后点击 **「更新并重启」** 即可自动完成升级。
- **自动更新**：打开 **「自动安装更新」** 后，每次启动程序且工作台空闲时会自动下载并升级。
- **安全与保留数据**：下载支持断点续传与 SHA-256 校验，仅替换程序文件，**完整保留你的个人设置、分析缓存与本地模型**。
- **首次从旧版迁移**：先关闭旧程序，将新版 ZIP 解压覆盖到原程序目录即可，之后便可直接使用应用内更新。

---

## 进阶：命令行用法 (CLI)

便携包目录中包含 `ASCliper.Cli.exe`，可用于批量处理、环境诊断或自动化脚本（源码开发时可将 `ASCliper.Cli.exe` 替换为 `dotnet run --project src/ASCliper.Cli --`）：

```powershell
# 检查硬件加速、FFmpeg 与本地模型状态
.\ASCliper.Cli.exe doctor

# 查看全部内置场景名称（供 --keep 参数使用）与模型清单
.\ASCliper.Cli.exe scenes
.\ASCliper.Cli.exe models

# 1. 全片场景分析
.\ASCliper.Cli.exe analyze <素材路径> --strictness balanced --out scene-analysis.json

# 仅对已有旧缓存补跑新增 4 类（未找到匹配缓存时会直接停止，不会触发全片重跑）
.\ASCliper.Cli.exe analyze <素材路径> --supplement --cache .\data\cache

# 2. 按指定场景导出成片（支持 --min-clip 设定最短片段秒数、--no-join-fade 关闭自适应过渡）
.\ASCliper.Cli.exe export scene-analysis.json --out .\output --keep EarCleaning,EarLicking,BreathMoan --min-clip 3

# 仅安装独立 ffmpeg.exe 时，视频导出使用 --precise；无损视频快切需要 FFmpeg 7.1 Shared DLL。
.\ASCliper.Cli.exe export scene-analysis.json --out .\output --precise
```

---

## 开发者：从源码构建与打包

### 环境要求

- Windows x64，安装 [.NET 10 SDK](https://dotnet.microsoft.com/)。

### 构建、测试与运行

```powershell
dotnet restore ASCliper.slnx
dotnet build ASCliper.slnx
dotnet test ASCliper.slnx

# 启动桌面应用
dotnet run --project src/ASCliper.App

# 实测 AST ONNX 多后端推理（可选）
dotnet run --project src/ASCliper.Cli -- verify-ast <ast-model-dir>
```

### 发布便携版

#### 方式一：GitHub Actions 手动发布（推荐）

打开 [Full Windows Release](https://github.com/0xddy/ASCliper/actions/workflows/full-release.yml)，点击 **Run workflow** 并保留默认分支 `main` 运行：

- 普通推送不会触发发布；编译最新代码请发起新运行（重跑旧任务仍会使用旧提交）。
- 工作流会构建包含 App、Worker、CLI、FFmpeg 及全后端运行库的 Windows x64 Native AOT ZIP（不含模型），自动创建标签为 `full-运行编号.尝试编号` 的 Release，并附带 SHA-256 校验值。

#### 方式二：本地构建便携包

- **完整 Release ZIP**（需安装 VS C++ 桌面开发工具链、Windows SDK、PowerShell 7.2+，输出至 `dist/releases/`）：
  ```powershell
  pwsh -File ./scripts/New-FullRelease.ps1
  ```
- **自定义便携版**（使用 [scripts/Publish-Portable.ps1](scripts/Publish-Portable.ps1)，自动写入 `PORTABLE.txt`，配置与缓存保存在同目录 `data/`）：
  ```powershell
  # 完整加速版（CUDA 12 + DirectML + Vulkan + CPU）
  powershell -ExecutionPolicy Bypass -File .\scripts\Publish-Portable.ps1 `
      -Edition Full -SelfContained -CreateZip `
      -FfmpegPath "path\to\ffmpeg.exe"

  # 精简通用版（DirectML + Vulkan + CPU，剔除 CUDA 原生库，体积缩减约 80%）
  powershell -ExecutionPolicy Bypass -File .\scripts\Publish-Portable.ps1 `
      -Edition Universal -SelfContained -CreateZip `
      -FfmpegPath "path\to\ffmpeg.exe"
  ```

---

## 更多文档

- 架构与技术实现细节：[docs/TECHNICAL_DESIGN.md](docs/TECHNICAL_DESIGN.md)
- 本地离线模型许可说明：[docs/model-licenses/README.md](docs/model-licenses/README.md)
