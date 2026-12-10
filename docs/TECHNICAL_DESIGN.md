# ASCliper 纯 C# (.NET 10) 技术方案与架构设计文档

> **项目目标**：参考 `ASMR-Cliper 0.6.22` 的底层音频与 AI 推理能力，使用 **纯 C# (.NET 10)** 重构新一代本地 AI ASMR 音视频剪辑工具，**彻底去除 Python 运行时依赖**。业务模式升级为 **两阶段「AI 场景智能分析 → 自由多选场景/片段 → 无损/精确导出」**：先全片识别并切分 ASMR 细分场景（如棉签掏耳、舔耳、低语、心跳、刷麦等）与非 ASMR 场景（如聊天杂谈、喝水休息、背景音乐等），分析完成后由用户自由多选需要保留的场景或单段，最后一键导出成片与节目单。

---

## 1. 设计目标与核心技术选型

### 1.1 核心架构决策

| 维度 | 选定技术栈 | 核心理由 |
|---|---|---|
| **开发语言与运行时** | **C# 14 / .NET 10 (`net10.0`)** | 统一全栈语言（UI + 引擎 + Worker + CLI + 测试），`TensorPrimitives` 硬件 SIMD + `MemoryMappedFile` 零拷贝 |
| **桌面 UI 框架** | **Avalonia UI 11 (`11.3.23`) + `Avalonia.Themes.Fluent` + `CommunityToolkit.Mvvm`** | Skia GPU 硬件渲染彻底消除 Win32 闪烁与 DPI 问题；内置 Fluent 动效与 Headless UI 自动化测试框架；天然具备跨平台扩展能力 |
| **AI 推理底座（方案 1）** | **ONNX Runtime (`1.24.4`) + Whisper.net (`1.9.1`)** | 全流程无 Python、纯进程内 C# 调用；运行时体积较双 Python + PyTorch 缩小 70%~85% |
| **GPU 硬件加速策略** | **NVIDIA CUDA 优先 + DirectML / Vulkan 全显卡兼容 + CPU 兜底** | NVIDIA 显卡走 CUDA + NVENC 获得最高吞吐；AMD / Intel 显卡及未装 CUDA 环境的设备自动走 DirectML (ONNX) + Vulkan (Whisper) |
| **大模型 ASR & 对齐** | **Whisper large-v3 / turbo (`Whisper.net`) + Qwen3-ASR-1.7B & Qwen3-ForcedAligner-0.6B (`ONNX Runtime` + `Microsoft.ML.Tokenizers` + `LibNMeCab`)** | 保留全部主力模型与成片复核能力；Qwen3-ASR 自控 KV-Cache 解码，ForcedAligner 单次非自回归 80ms 槽位对齐 |
| **声学与语义分类** | **Silero VAD (ONNX) + AST 527 类 (ONNX) + CLAP 双塔 (ONNX)** | 直接复用原项目 `AST model.onnx`；CLAP Text Tower 预编码静态缓存，大幅加速 V4/轻语/饮水/过渡/节目单 |
| **音视频媒体引擎** | **`FFmpeg.AutoGen 7.1.1`**（绑定 FFmpeg 7.1 Shared DLL）+ 可选独立解码校验 | 1:1 复刻 PyAV 的 `AVPacket`/`AVFrame` 级控制（GOP 索引、Open-GOP 防护、逐包 SHA-256 无损复制、NVENC/x264/x265 单帧精确切割、流式浮点淡化） |
| **音频 DSP 特征提取** | **纯 C# (`ASCliper.Dsp`) + `System.Numerics.Tensors`** | 零 NumPy/SciPy/Librosa 依赖，实现 512/1024 点实数 FFT、Kaldi/Slaney Mel 滤波器组、高频占比/频谱质心、多声道 RMS/Peak 与淡化包络 |

---

## 2. 系统分层架构与进程拓扑

### 2.1 分层与模块依赖图

```mermaid
flowchart TD
    App["ASCliper.App (Avalonia UI 11+ / MVVM)"]
    Cli["ASCliper.Cli (命令行 / 回归与基准测试)"]
    Protocol["Named Pipe JSON-RPC + MemoryMappedFile + Windows Job Object"]
    Worker["ASCliper.Worker (同源 C# 隔离工作进程)"]

    subgraph PureManaged["纯托管 C# 核心层 (零 Native DLL 依赖)"]
        Core["ASCliper.Core (配置/规则引擎/V2-V3-V4规划/缓存/节目单)"]
        Dsp["ASCliper.Dsp (FFT/AST&CLAP Mel/过渡频谱/静音与淡化)"]
    end

    subgraph Adapters["原生能力适配层 (无 Python)"]
        Media["ASCliper.Media (FFmpeg.AutoGen 7.1)"]
        InfBase["ASCliper.Inference (统一接口 + 硬件探测 + 调度)"]
        InfWhisper["ASCliper.Inference.Whisper (Whisper.net: CUDA -> Vulkan -> CPU)"]
        InfOnnx["ASCliper.Inference.Onnx (ORT 1.24.4: CUDA -> DirectML -> CPU)"]
    end

    App --> Protocol --> Worker
    Cli --> Worker
    Worker --> Core
    Worker --> Dsp
    Worker --> Media
    Worker --> InfBase
    InfBase --> InfWhisper
    InfBase --> InfOnnx
    InfOnnx --> Dsp
```

### 2.2 为什么保留“同源 C# Worker 进程”？

1. **显存 100% 彻底回收**：在 8~12 GB 显卡（如 RTX 4070 Ti）上顺序运行 Whisper (3GB)、Qwen3-ASR (1.7B) + Aligner (0.6B)、AST、CLAP 时，某些原生推理引擎的 GPU Arena 分配器在 `Dispose()` 后不会立即将显存归还 OS。通过独立 `ASCliper.Worker` 进程（甚至支持按重阶段隔离），退出即可确保 OS 100% 回收全部显存与句柄。
2. **安全强制取消与崩溃隔离**：`ASCliper.App` 使用 Windows Job Object (`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`) 托管 `ASCliper.Worker`。用户点击取消或底层 Native 库发生异常时，可瞬间终止 Worker 树而不影响 UI 进程与处理记录落盘。
3. **零拷贝 IPC**：UI 与 Worker 共享 `ASCliper.Core` 强类型协议契约，控制事件走 Named Pipe JSON-RPC，PCM 大数组直接走 `MemoryMappedFile`，彻底淘汰旧版临时 `.npy` 文件中转。

---

## 3. GPU 双后端兼容架构（NVIDIA CUDA 优先 + DirectML / Vulkan 增强）

这是本项目区别于常规 .NET AI 工程的关键底层设计。

### 3.1 ONNX Runtime CUDA + DirectML 双 Native 隔离与动态路由

`Microsoft.ML.OnnxRuntime.Gpu.Windows` 与 `Microsoft.ML.OnnxRuntime.DirectML` 都会输出同名文件 `onnxruntime.dll`，若直接同时引用会产生原生文件覆盖冲突。

**解决方案（编译期分目录打包 + 运行期 `DllImportResolver` 动态路由）**：
1. 核心库 `ASCliper.Inference.Onnx` **仅引用托管层 `Microsoft.ML.OnnxRuntime.Managed 1.24.4`**（统一 ABI 版本，与 CUDA 1.24.4 / DirectML 1.24.4 严格对齐）。
2. 可执行宿主（`ASCliper.Worker` / `ASCliper.Cli`）通过 `ExcludeAssets="all" GeneratePathProperty="true"` 引入两个原生包，在 MSBuild 后自动将原生 DLL 拷贝至独立子目录：
   - `runtimes/onnx-cuda/`：`onnxruntime.dll`、`onnxruntime_providers_shared.dll`、`onnxruntime_providers_cuda.dll`
   - `runtimes/onnx-directml/`：`onnxruntime.dll`、`DirectML.dll`
3. 进程启动执行首次推理前，`OnnxRuntimeBootstrapper.Initialize(...)` 通过 `NativeLibrary.SetDllImportResolver(typeof(InferenceSession).Assembly, ...)` 按以下优先级解析并加载原生库：
   - `ExecutionBackendPreference.Auto`（默认）：
     1. 检测 NVIDIA GPU 与 CUDA 运行库可用性 -> 绑定 `runtimes/onnx-cuda/`，注册 `CUDAExecutionProvider`（优先 FP16/BF16）；
     2. 若不可用（AMD / Intel 显卡或未安装 CUDA Toolkit）-> 绑定 `runtimes/onnx-directml/`，注册 `DmlExecutionProvider`（DirectX 12 全显卡通用，免装 CUDA）；
     3. 兜底 -> `CPUExecutionProvider`（限线程，避免占满前台系统）。
   - 支持用户显式指定：`Cuda` / `DirectML` / `Cpu`。

### 3.2 Whisper.net 多运行时路由（CUDA -> Vulkan -> CPU）

`Whisper.net 1.9.1` 原生支持多运行时包共存：
- 同时引入 `Whisper.net.Runtime.Cuda12`、`Whisper.net.Runtime.Vulkan`、`Whisper.net.Runtime`（CPU）。
- 通过 `RuntimeOptions.RuntimeLibraryOrder` 动态指定优先级：
  - `Auto`：`[RuntimeLibrary.Cuda, RuntimeLibrary.Vulkan, RuntimeLibrary.Cpu]`
  - `Cuda`：`[RuntimeLibrary.Cuda]`（失败明确报错或按配置降级）
  - `DirectML / Vulkan`：`[RuntimeLibrary.Vulkan, RuntimeLibrary.Cpu]`（AMD / Intel 显卡走 Vulkan GPU 加速）
  - `Cpu`：`[RuntimeLibrary.Cpu]`

### 3.3 视频精确切割硬件编码降级链

在 `ASCliper.Media` 中，当输出模式为「视频（精确切割）」时：
- `Auto / Cuda`：优先尝试 `h264_nvenc` / `hevc_nvenc`（10-bit 自动映射 `yuv420p10le -> p010le`，preset `p5`, `rc=vbr`, `cq=18`, `bf=0`）；
- `DirectML / Vulkan`（非 N 卡环境）：可扩展尝试 `h264_amf` / `hevc_amf`（AMD）或 `h264_qsv` / `hevc_qsv`（Intel）；
- 统一兜底：任意硬件编码器初始化或编码失败，立即清理临时文件并无感回退 `libx264` / `libx265`（`crf=18`, 限 2 线程）。

---

## 4. 五大 AI 模型纯 C# 推理详细设计

### 4.1 Silero VAD (`IVadDetector`)
- **模型**：`silero_vad.onnx`（~2 MB，16 kHz 单声道，512 样本窗口 + LSTM 状态张量 `h`/`c`）。
- **实现**：`OnnxSileroVadDetector` 运行在 CPU EP（极轻量，1 小时音频耗时 < 1 秒），输出与原版一致的 `VadOptions` 语义参数（`threshold=0.35`, `min_speech_duration_ms=180`, `min_silence_duration_ms=350`, `speech_pad_ms=350`, `max_speech_duration_s=28`）。

### 4.2 AST AudioSet 527 类声学分类 (`IAcousticClassifier`)
- **模型**：直接复用 `Xenova/ast-finetuned-audioset-10-10-0.4593` 的 `onnx/model.onnx`（347 MB）与 `config.json` (`id2label`)。
- **纯 C# 特征前处理（`AstFeatureExtractor`）**：
  - 与原版 `acoustic_features.py` 数值严格对齐：16 kHz float64 -> 400 样本帧长、160 样本步长、截断至最多 1024 帧 -> 逐帧去直流 -> `0.97` 预加重 -> Hanning 窗 -> 512 点实数 FFT（`Complex32` 精度舍入）-> 功率谱 -> 128-bin Kaldi Mel 滤波 -> `ln(max(1.192092955078125e-7, x))` -> 零填充至 `[1024, 128]` -> `(x - (-4.2677393)) / (4.5689974 * 2)` 归一化。
- **批推理与缓存**：`batch_size=8`，输出经 Sigmoid 映射为 527 类分数并汇总为 `AcousticSummary`（含独立的 `Whispering`、`Voiced`、`Lexical`、`Expressive`、`SoftLaugh`、`LoudLaugh`、`Heartbeat`、`Tapping`、`Airflow`、`Liquid`、`Container`、`Impact`、`Texture`、`Music`），每 160 窗口原子写入 `acoustic-cache.json` (`events-v6`)。

### 4.3 CLAP 双塔声音语义匹配 (`ISemanticMatcher`)
- **模型**：`Xenova/clap-htsat-unfused` 拆分 ONNX：
  - `onnx/text_model.onnx`（RoBERTa Text Encoder + 512 维投影）
  - `onnx/audio_model.onnx`（HTSAT Audio Encoder + 512 维投影）
- **核心优化：静态文本向量缓存**
  - 利用 `Microsoft.ML.Tokenizers`（RoBERTa BPE，加载 `vocab.json` + `merges.txt`）编码语义库和节目单全部固定英文 Prompt。
  - 每个 Prompt 集仅推理一次 `text_model.onnx`，缓存 L2 归一化后的 `[M, 512]` 浮点矩阵；运行时每批次 8 个音频窗仅跑 `audio_model.onnx` 输出 `[B, 512]`，再用 `TensorPrimitives.Dot` 计算余弦相似度矩阵。
- **纯 C# 音频前处理（`ClapFeatureExtractor`）**：
  - 16 kHz -> 48 kHz 高精度重采样（`libswresample` 或纯 C# 3x 多相滤波），不足 10 秒按重复填充 (`repeatpad`)，超长裁剪 -> 1024 点 RFFT、hop 480、Hann 窗 -> 64-bin Slaney Mel -> `10 * log10(max(power, 1e-10))` -> `[B, 1, 1001, 64]`。

### 4.4 Whisper large-v3 / large-v3-turbo (`WhisperSpeechRecognizer`)
- **模型**：标准 GGML 权重 `ggml-large-v3.bin` / `ggml-large-v3-turbo.bin`（支持 FP16 / Q8_0 量化）。
- **核心能力映射**：
  - 语言自动检测：`DetectLanguageWithProbability`（取前 180 秒经 VAD 过滤的音频，支持弹窗人工确认与改选语言）。
  - 双通道扫描：遵循原版 600 秒分块 + JSONL 断点续传；每块执行 **Pass 1（VAD 切片）** + **Pass 2（28 秒连续覆盖切片）**。
  - 词级时间戳与幻觉过滤：启用 `.WithTokenTimestamps()` 与 DTW 对齐，结合 Token 概率、`NoSpeechProbability`、ZLib `compression_ratio`、非语素正则（`NONLEX`）与通用片尾幻觉正则（`GENERIC`）过滤误检。

### 4.5 Qwen3-ASR-1.7B + Qwen3-ForcedAligner-0.6B (`Qwen3AsrRecognizer`)
这是纯 C# 原生跑多模态大模型的重点模块，设计为 **纯 C# 自回归编排 + ONNX Runtime 执行**：

1. **Qwen3-ASR-1.7B 推理管线**：
   - **音频前端**：纯 C# 128-bin Whisper-style Log-Mel 频谱提取 -> `conv_frontend.onnx`（下采样 480 通道）-> `encoder.onnx`（24 层音频 Transformer，输出 2048 维音频特征序列）。
   - **文本模板与 Tokenizer**：使用 `Microsoft.ML.Tokenizers` 加载 Qwen3 BPE 词表（`vocab.json` + `merges.txt`，151,936 词表），按 `chat_template` 拼接 `<|audio_start|>` (`151669`) + N 个 `<|audio_pad|>` (`151676`) + `<|audio_end|>` (`151670`) + 语言引导指令。
   - **Prefill & Decode 自回归循环（纯 C# 管理 KV-Cache）**：
     - 首步将文本 Embedding 与 Audio Encoder 输出按 `<|audio_pad|>` 位置融合，执行 `decoder_prefill.onnx`（或统一 `decoder_with_past.onnx`）获取首批 Logits 与 28 层 GQA KV-Cache（`8 kv_heads × 128 head_dim`）；
     - 循环贪心解码（`temperature=0`, `max_new_tokens=256`, `eos_token` 终止），在 C# 中直接复用 `OrtValue` 绑定 KV-Cache，零额外拷贝。
2. **Qwen3-ForcedAligner-0.6B 非自回归强制对齐**：
   - **多语种词切分器（`MultilingualWordSplitter`）**：
     - 中文：逐汉字切分；
     - 英文/拉丁语：按空白与标点切分；
     - 日文：纯 C# `LibNMeCab` 形态素分词（替代 Python `nagisa`）；
     - 韩文：按空格与标点切分（替代 Python `soynlp` 基础切词）。
   - **单次前向对齐**：在每个词后插入 `<timestamp>` 占位符（`token_id=151705`），连同音频特征送入 `aligner.onnx`（28 层 Qwen3-0.6B + `5000` 分类头），对每个 `<timestamp>` 位置取 `argmax × 80ms` 即得真实词级起止时间戳。
   - **对齐质量防护（复刻 `qwen_alignment_issue`）**：严格校验塌缩率（有效词 < 60%）、异常拉长单短词、词密度 > 30 字/秒；定位不可靠结果仅标为 `review_only` 待复听，绝不触发盲目扩大删除。

---

## 5. 两阶段场景驱动业务模式与流水线设计（核心业务变更）

与旧版“选定规则后黑盒一次性剪辑导出”不同，ASCliper 采用 **分析与导出解耦（Analyze First, Select Freely, Export Fast）** 的两阶段架构：

### 5.1 场景分类体系（可扩展 Scene Catalog）

分析阶段将整条音视频时间轴切分为连续且带置信度与证据摘要的场景片段（`SceneSegment`），归类为两大分组：

| 分组 | 场景标识 (`SceneCategory`) | 显示名称 | 默认勾选 | 核心识别模型协作 |
|---|---|---|---|---|
| **ASMR 场景** | `EarCleaning` | 棉签掏耳 / 采耳 | ✅ | CLAP 细粒度掏耳/棉签 Prompt + AST 摩擦/近麦纹理 |
| **ASMR 场景** | `EarLicking` | 舔耳 / 湿润口腔音 | ✅ | CLAP 湿润口腔/舔耳 Prompt + AST `Squish/Squelch/Mouth` |
| **ASMR 场景** | `MouthClicks` | 唇音 / 干口腔轻响 | ✅ | CLAP 干口腔/唇音 Prompt + AST 口腔纹理 |
| **ASMR 场景** | `Whispering` | 低语 / 耳语 | ✅ | AST `Whispering` + CLAP 耳语 vs 普通说话对比 + ASR 文本摘要 |
| **ASMR 场景** | `BreathMoan` | 娇喘 / 喘息 | ✅ | CLAP 轻柔喘息/娇喘 Prompt + AST `Pant/Sigh/Gasp/Moan`（与高声喊叫分离） |
| **ASMR 场景** | `Brushing` | 刷麦 / 轻刷 | ✅ | CLAP 刷麦 Prompt + AST 刷擦特征 |
| **ASMR 场景** | `RubbingScratching` | 摩擦 / 抓挠 | ✅ | CLAP 摩擦抓挠 Prompt + AST `Rub/Scratch/Scrape` |
| **ASMR 场景** | `Tapping` | 道具敲击 | ✅ | CLAP 规律敲击 Prompt + AST `Tap/Knock` 连续性 |
| **ASMR 场景** | `Crinkling` | 揉纸 / 搓袋沙沙声 | ✅ | CLAP 沙沙声 Prompt + AST `Crackle/Rustle/Crinkling` |
| **ASMR 场景** | `Heartbeat` | 心跳 | ✅ | CLAP 心跳 Prompt + AST `Heart sounds, heartbeat` |
| **ASMR 场景** | `WaterLiquid` | 水声 / 液体 ASMR | ✅ | CLAP 轻柔水声 Prompt（排除饮水吞咽） |
| **ASMR 场景** | `SoftLaughter` | 轻笑 | ✅ | AST `Giggle/Snicker/Chuckle` |
| **ASMR 场景** | `MixedAsmr` | 混合 ASMR | ✅ | 多类 ASMR 正向分数接近且无干扰否决 |
| **非 ASMR 场景** | `Chatting` | 聊天杂谈 / 普通说话 | ❌ | Whisper / Qwen3-ASR + ForcedAligner 词级边界 + AST/CLAP 普通说话 |
| **非 ASMR 场景** | `LoudLaughter` | 大笑 / 情绪爆发 | ❌ | AST `Belly laugh/Shout/Screaming` |
| **非 ASMR 场景** | `DrinkingBreak` | 喝水 / 拧瓶盖休息 | ❌ | CLAP 饮水+吞咽+瓶盖顺序核验 + AST 液体/杯具 |
| **非 ASMR 场景** | `VapingAirflow` | 呼气 / 烟雾气流 | ❌ | AST `Spray/Steam/Hiss/Sizzle` + 呼吸上下文 |
| **非 ASMR 场景** | `BackgroundMusic` | 背景音乐 | ❌ | AST `Music` + CLAP 音乐描述 |
| **非 ASMR 场景** | `SuddenImpact` | 物品掉落 / 突兀撞击 | ❌ | AST 撞击标签 + 局部能量突变检测 |
| **非 ASMR 场景** | `SilenceOrNoise` | 长静音 / 空白背景残留 | ❌ | 20ms 多声道 RMS/Peak + 音色突降过渡检查 |
| **待确认** | `Uncertain` | 未知 / 待复听片段 | ❌ | 低相似度或 ASR 对齐异常，由用户自行试听决定是否勾选 |

> [!TIP]
> **一次分析，多次自由导出**：分析结果按媒体指纹持久化缓存为 `scene-analysis.json`。用户既可以只勾「棉签掏耳 + 舔耳」导出助眠纯享版，也可以立刻改勾「低语 + 心跳」再导出第二版，甚至反向只勾「聊天杂谈」导出杂谈切片——**完全无需重复跑 AI 模型**！

### 5.2 两阶段核心流程

```mermaid
flowchart LR
    Input["输入音频/视频"] --> S1["阶段 A：全片场景分析 (Analyze)"]
    subgraph S1Detail["阶段 A 内部子步骤 (结果持久化缓存)"]
        A1["A1. 音轨提取与 16kHz 分析轨"]
        A2["A2. Silero VAD + Whisper / Qwen3-ASR 词级语音定位"]
        A3["A3. AST 527 类声学事件扫描 (释放显存)"]
        A4["A4. CLAP 细分 ASMR 场景语义匹配 (棉签掏耳/舔耳/低语/心跳/杂谈等)"]
        A5["A5. 场景边界融合、平滑合并与自然切点吸附"]
        A1 --> A2 --> A3 --> A4 --> A5
    end
    S1 --> UI["交互式场景工作台 (按类别多选 / 单段微调 / 实时预估时长)"]
    UI --> S2["阶段 B：按用户勾选导出 (Export)"]
    subgraph S2Detail["阶段 B 内部子步骤"]
        B1["B1. 合并选中片段 + 空窗期压缩 (默认 1.5s)"]
        B2["B2. 音轨处理 (可选首尾/接缝淡化 + 源编码/FLAC/PCM/AAC)"]
        B3["B3. 可选成片复核 (仅在未勾选聊天杂谈时查漏)"]
        B4["B4. 视频原包无损复制 / NVENC 单帧精确切割 + 逐包 SHA-256 与解码校验"]
        B5["B5. 原子发布成片 + 基于选中场景直接生成精准节目单"]
        B1 --> B2 --> B3 --> B4 --> B5
    end
```

### 5.3 识别严格程度与上下文语气预判（继承老版核心优势）
- **`RecognitionStrictness`（宽松 / 均衡 / 严格）**：
  - **宽松 (`Relaxed`)**：降低正向场景门槛，保护连续短段动作，上下语气预判仅做极轻量微调（≤ 1.0s / 1.2s）；
  - **均衡 (`Balanced`，默认)**：启用上下文语气预判（默认前 2.5s / 后 3.5s 内搜寻自然低能量谷值），平衡听感连贯与时长保留；
  - **严格 (`Strict`)**：提高 ASMR 场景确认门槛并要求多窗支持，强化上下语气预判（前 ≥ 5.0s / 后 ≥ 7.0s，避开准备吸气与拖尾），开启带话语密度保护的密集杂谈合并（默认 20s 间隔）与短碎片过滤。

### 5.4 导出阶段继承的高标准音视频与校验能力
- **自然边界与空窗压缩**：支持对选中场景边界向低能量静音处平滑吸附，并按 `MaxPauseSeconds`（默认 `1.5s`，可调 `0.3–10s`）裁剪跨片段超限空窗。
- **首尾与接缝淡化**：默认首尾各 `0.5s` 淡入/淡出，可选片段接缝各 `0.3s` 淡化；关闭淡化且选择「跟随源编码」时恢复纯原包无损复制。
- **视频原编码 & 精确切割**：原编码按完整 GOP 向内对齐并逐包 SHA-256 核验；精确切割支持单帧边界（优先 `NVENC`，失败回退 `AMF/QSV/libx264/libx265`），完整保留分辨率、VFR、10-bit 色彩与旋转矩阵。
- **可选成片人声复核**：当用户**取消勾选「聊天杂谈」**且开启成片复核时，仍支持使用完整 ASR 模型（Whisper large-v3 / Qwen3-ASR）复核实际导出音轨，漏网说话记入待复听或触发自动重剪。
- **精准同步节目单**：直接根据最终导出的选中场景与实际 `ClipSegmentMapping` 时间映射生成 `节目单.txt / .csv / .json`，零重复推理。

---

## 6. 解决方案工程结构与代码框架规划

```text
ASCliper/
├── ASCliper.slnx                         # .NET 10 现代化解决方案文件
├── Directory.Build.props                 # 统一 net10.0, Nullable, ImplicitUsings, 警告策略
├── Directory.Packages.props              # NuGet 中央包版本管理 (CPM)
├── docs/
│   └── TECHNICAL_DESIGN.md               # 本文档
├── src/
│   ├── ASCliper.Core/                    # 领域模型、配置校验、V2/V3/V4规划、排除/轻语/饮水/过渡/空窗/节目单、任务缓存、IPC契约
│   ├── ASCliper.Dsp/                     # 纯 C# 音频 DSP（Radix-2 RFFT、AST/CLAP Mel、频谱质心、多声道静音、淡化包络）
│   ├── ASCliper.Media/                   # FFmpeg.AutoGen 7.1 封装（媒体探测、GOP/帧索引、无损包复制、NVENC精确切割、淡化编码）
│   ├── ASCliper.Inference/               # 统一 AI 推理抽象接口、硬件后端探测与模型目录清单
│   ├── ASCliper.Inference.Whisper/       # Whisper.net 1.9.1 适配器（CUDA -> Vulkan -> CPU，DTW 词时间戳与幻觉过滤）
│   ├── ASCliper.Inference.Onnx/          # ONNX Runtime 1.24.4 双后端路由（CUDA -> DirectML -> CPU）+ Silero/AST/CLAP/Qwen3
│   ├── ASCliper.Worker/                  # 独立 C# 工作进程（显存隔离 + 7阶段流水线编排 + Named Pipe IPC）
│   ├── ASCliper.Cli/                     # CLI 入口（run / doctor / menu / inspect-gpu）
│   └── ASCliper.App/                     # Avalonia UI 11+ 现代 Fluent 桌面客户端（5页导航、自动防抖保存、模型下载管理）
└── tests/
    ├── ASCliper.Core.Tests/              # 领域规则、配置校验、区间运算、空窗规划、Qwen对齐校验单测
    ├── ASCliper.Dsp.Tests/               # FFT、Mel 滤波器组、RMS/Peak、淡化包络单测
    ├── ASCliper.Inference.Tests/         # 硬件路由优先级、多语种词切分、模型目录校验单测
    └── ASCliper.App.Tests/               # Avalonia Headless UI 导航、自动保存与控件状态回归测试
```

---

## 7. 迭代实施里程碑

| 阶段 | 核心交付 | 验收标准 |
|---|---|---|
| **M0：架构与工程骨架（当前阶段）** | 完整 `ASCliper.slnx` 9 个工程 + 4 个测试工程、双 GPU 后端路由机制、核心领域模型/接口/DSP基础实现、Avalonia 5页框架 | `dotnet build` 零错误、`dotnet test` 全部通过（含 Avalonia Headless UI 测试） |
| **M1：核心算法与 DSP 数值对齐** | 完整移植 `exclusions` / `planner` / `pauses` / `whispering` / `drinking` / `transitions` / `program_menu` / `task_cache` 与 AST/CLAP 特征提取 | 与原版 Python fixtures 输出 100% 逻辑一致，AST/CLAP Mel 误差 < 1e-5 |
| **M2：媒体引擎 + Whisper/AST/CLAP 闭环** | 完整实现 `FFmpeg.AutoGen` 无损复制/精确切割/流式淡化 + Silero VAD + AST + CLAP + Whisper.net | CLI 端到端跑通音视频 V2/V3/V4 剪辑、复核与节目单，逐包 SHA-256 与解码校验全通过 |
| **M3：Qwen3-ASR-1.7B + ForcedAligner 落地** | 完成 Qwen3-ASR ONNX KV-Cache 解码循环 + ForcedAligner-0.6B 单次对齐 + `LibNMeCab` 日文分词 + Qwen 复核规则 | 真实中/日/韩/英 ASMR 录音实测通过，显存峰值稳定在 12 GB 以内 |
| **M4：桌面端打磨与双加速版分发** | 完善模型/运行时断点下载器、语言确认弹窗、历史播放与待复听定位、便携打包脚本（CUDA 优先版 & DirectML/Vulkan 通用版） | 全套 Headless UI 测试 + 实机音视频回归验证通过 |
