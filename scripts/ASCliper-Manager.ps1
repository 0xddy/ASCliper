#Requires -Version 5.1
[CmdletBinding()]
param(
    [string]$RenderPreviewPath = ""
)

$ErrorActionPreference = "Stop"

# 确保运行在 STA 线程（WPF 必需）
if ([System.Threading.Thread]::CurrentThread.GetApartmentState() -ne [System.Threading.ApartmentState]::STA) {
    $relaunchArgs = @("-NoProfile", "-ExecutionPolicy", "Bypass", "-STA", "-File", $PSCommandPath)
    if (-not [string]::IsNullOrWhiteSpace($RenderPreviewPath)) {
        $relaunchArgs += @("-RenderPreviewPath", $RenderPreviewPath)
    }
    Start-Process -FilePath "powershell.exe" -ArgumentList $relaunchArgs -WindowStyle Hidden
    exit 0
}

Add-Type -AssemblyName PresentationFramework
Add-Type -AssemblyName PresentationCore
Add-Type -AssemblyName WindowsBase
Add-Type -AssemblyName System.Windows.Forms

# -----------------------------------------------------------------------------
# 异步进程执行器（C# 5，线程安全 ConcurrentQueue + 完整进程树终止 + ANSI 清理）
# -----------------------------------------------------------------------------
if (-not ([System.Management.Automation.PSTypeName]"AscliperManager.TaskRunner").Type) {
    $runnerSource = @'
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace AscliperManager
{
    public sealed class TaskRunner
    {
        private static readonly Regex AnsiRegex = new Regex(@"\x1B\[[0-9;?]*[ -/]*[@-~]", RegexOptions.Compiled);

        private readonly ConcurrentQueue<string> _lines = new ConcurrentQueue<string>();
        private readonly object _sync = new object();
        private Process _process;
        private Stopwatch _stopwatch;
        private volatile bool _isRunning;
        private volatile bool _wasCancelled;
        private volatile int _exitCode;

        public bool IsRunning { get { return _isRunning; } }
        public bool WasCancelled { get { return _wasCancelled; } }
        public int ExitCode { get { return _exitCode; } }
        public TimeSpan Elapsed
        {
            get
            {
                Stopwatch sw = _stopwatch;
                return sw != null ? sw.Elapsed : TimeSpan.Zero;
            }
        }

        public void Start(string fileName, string arguments, string workingDirectory)
        {
            lock (_sync)
            {
                if (_isRunning)
                {
                    throw new InvalidOperationException("已有任务正在运行中。");
                }

                string dummy;
                while (_lines.TryDequeue(out dummy)) { }

                _wasCancelled = false;
                _exitCode = 0;

                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = fileName;
                psi.Arguments = arguments ?? string.Empty;
                psi.WorkingDirectory = workingDirectory;
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                psi.StandardOutputEncoding = Encoding.UTF8;
                psi.StandardErrorEncoding = Encoding.UTF8;
                psi.EnvironmentVariables["DOTNET_CLI_FORCE_UTF8_ENCODING"] = "true";
                psi.EnvironmentVariables["DOTNET_NOLOGO"] = "true";
                psi.EnvironmentVariables["NO_COLOR"] = "1";
                psi.EnvironmentVariables["TERM"] = "dumb";

                Process proc = new Process();
                proc.StartInfo = psi;
                proc.EnableRaisingEvents = true;

                proc.OutputDataReceived += delegate(object sender, DataReceivedEventArgs e)
                {
                    if (e.Data != null)
                    {
                        _lines.Enqueue(StripAnsi(e.Data));
                    }
                };

                proc.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs e)
                {
                    if (e.Data != null)
                    {
                        _lines.Enqueue("[ERR] " + StripAnsi(e.Data));
                    }
                };

                proc.Exited += delegate(object sender, EventArgs e)
                {
                    try
                    {
                        proc.WaitForExit();
                        _exitCode = proc.ExitCode;
                    }
                    catch
                    {
                        _exitCode = -1;
                    }
                    finally
                    {
                        if (_stopwatch != null)
                        {
                            _stopwatch.Stop();
                        }
                        _isRunning = false;
                    }
                };

                _stopwatch = Stopwatch.StartNew();
                _process = proc;
                _isRunning = true;

                if (!proc.Start())
                {
                    _isRunning = false;
                    _stopwatch.Stop();
                    throw new InvalidOperationException("无法启动进程：" + fileName);
                }

                proc.BeginOutputReadLine();
                proc.BeginErrorReadLine();
            }
        }

        public string[] DrainLines(int maxCount)
        {
            List<string> batch = new List<string>();
            string line;
            while (batch.Count < maxCount && _lines.TryDequeue(out line))
            {
                batch.Add(line);
            }
            return batch.ToArray();
        }

        public void Cancel()
        {
            Process proc;
            lock (_sync)
            {
                if (!_isRunning || _process == null)
                {
                    return;
                }
                _wasCancelled = true;
                proc = _process;
            }

            try
            {
                if (!proc.HasExited)
                {
                    ProcessStartInfo killPsi = new ProcessStartInfo();
                    killPsi.FileName = "taskkill.exe";
                    killPsi.Arguments = "/PID " + proc.Id + " /T /F";
                    killPsi.UseShellExecute = false;
                    killPsi.CreateNoWindow = true;
                    Process killer = Process.Start(killPsi);
                    if (killer != null)
                    {
                        killer.WaitForExit(4000);
                        killer.Dispose();
                    }
                }
            }
            catch
            {
                try
                {
                    if (!proc.HasExited)
                    {
                        proc.Kill();
                    }
                }
                catch { }
            }
        }

        private static string StripAnsi(string input)
        {
            if (string.IsNullOrEmpty(input))
            {
                return string.Empty;
            }
            return AnsiRegex.Replace(input, string.Empty);
        }
    }
}
'@
    Add-Type -TypeDefinition $runnerSource -Language CSharp
}

# -----------------------------------------------------------------------------
# 路径与环境初始化
# -----------------------------------------------------------------------------
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$solutionPath = Join-Path $repoRoot "ASCliper.slnx"
$buildNativeScriptPath = Join-Path $repoRoot "scripts\Build-Native.ps1"
$publishScriptPath = Join-Path $repoRoot "scripts\Publish-Portable.ps1"
$nativeRunDir = Join-Path $repoRoot "dist\ASCliper-native-run"
$iconPath = Join-Path $repoRoot "src\ASCliper.App\Assets\ascliper.ico"
$distRoot = Join-Path $repoRoot "dist"
$modelsRoot = Join-Path $nativeRunDir "models"
$outputRoot = Join-Path $repoRoot "output"

function Get-DotnetSdkVersion {
    try {
        $v = (& dotnet --version 2>$null | Select-Object -First 1)
        if (-not [string]::IsNullOrWhiteSpace($v)) {
            return $v.Trim()
        }
    } catch { }
    return "未检测到"
}

function Find-DefaultFfmpeg {
    $candidates = @(
        (Join-Path $repoRoot "runtimes\ffmpeg\ffmpeg.exe"),
        (Join-Path $repoRoot "src\ASCliper.App\bin\Release\net10.0\runtimes\ffmpeg\ffmpeg.exe"),
        (Join-Path $repoRoot "src\ASCliper.App\bin\Debug\net10.0\runtimes\ffmpeg\ffmpeg.exe")
    )
    foreach ($c in $candidates) {
        if (Test-Path $c) { return $c }
    }
    try {
        $cmd = Get-Command "ffmpeg.exe" -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($cmd -and (Test-Path $cmd.Source)) {
            return $cmd.Source
        }
    } catch { }
    return ""
}

function Get-RepoRunningAscliperProcesses {
    $result = @()
    $normalizedRoot = $repoRoot.TrimEnd('\') + '\'
    $procs = Get-Process -Name "ASCliper.App", "ASCliper.Worker" -ErrorAction SilentlyContinue
    foreach ($p in $procs) {
        try {
            $exePath = $p.Path
            if (-not [string]::IsNullOrWhiteSpace($exePath) -and $exePath.StartsWith($normalizedRoot, [System.StringComparison]::OrdinalIgnoreCase)) {
                $result += $p
            }
        } catch { }
    }
    return $result
}

function Stop-RepoAscliperProcesses([scriptblock]$logCallback) {
    $procs = @(Get-RepoRunningAscliperProcesses)
    if ($procs.Count -eq 0) {
        return 0
    }

    foreach ($p in $procs) {
        if ($p.ProcessName -eq "ASCliper.App") {
            try { $null = $p.CloseMainWindow() } catch { }
        }
    }

    $deadline = [DateTime]::UtcNow.AddMilliseconds(1500)
    while ([DateTime]::UtcNow -lt $deadline) {
        $still = @(Get-RepoRunningAscliperProcesses)
        if ($still.Count -eq 0) { break }
        Start-Sleep -Milliseconds 120
    }

    $remaining = @(Get-RepoRunningAscliperProcesses)
    foreach ($p in $remaining) {
        try {
            Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue
        } catch { }
    }

    Start-Sleep -Milliseconds 250
    if ($null -ne $logCallback) {
        & $logCallback ("已结束 {0} 个运行中的 ASCliper 进程。" -f $procs.Count)
    }
    return $procs.Count
}

function Open-FolderInExplorer([string]$folderPath, [bool]$createIfMissing = $false) {
    if ($createIfMissing -and -not (Test-Path $folderPath)) {
        New-Item -ItemType Directory -Path $folderPath -Force | Out-Null
    }
    if (Test-Path $folderPath) {
        Start-Process -FilePath "explorer.exe" -ArgumentList ('"' + $folderPath + '"')
        return $true
    }
    return $false
}

function Escape-PsSingleQuoted([string]$value) {
    if ($null -eq $value) { return "" }
    return $value.Replace("'", "''")
}

# -----------------------------------------------------------------------------
# Daylight Atelier WPF XAML 界面定义
# -----------------------------------------------------------------------------
[xml]$xaml = @'
<Window xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
        xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
        Title="ASCliper 管理台"
        Width="1160" Height="830"
        MinWidth="980" MinHeight="640"
        WindowStartupLocation="CenterScreen"
        Background="#F6F7FA"
        FontFamily="Segoe UI Variable, Microsoft YaHei UI, Segoe UI"
        UseLayoutRounding="True"
        SnapsToDevicePixels="True"
        TextOptions.TextFormattingMode="Display">
    <Window.Resources>
        <DropShadowEffect x:Key="CardShadow" Color="#0F172A" Opacity="0.045" BlurRadius="14" ShadowDepth="2" Direction="270"/>
        <DropShadowEffect x:Key="PillShadow" Color="#0F172A" Opacity="0.07" BlurRadius="4" ShadowDepth="1" Direction="270"/>

        <Style TargetType="ScrollBar">
            <Setter Property="Width" Value="7"/>
            <Setter Property="MinWidth" Value="7"/>
            <Setter Property="Background" Value="Transparent"/>
            <Setter Property="Template">
                <Setter.Value>
                    <ControlTemplate TargetType="ScrollBar">
                        <Grid Background="Transparent" Margin="1,2">
                            <Track x:Name="PART_Track" IsDirectionReversed="True">
                                <Track.DecreaseRepeatButton>
                                    <RepeatButton Command="ScrollBar.PageUpCommand" Opacity="0" IsTabStop="False"/>
                                </Track.DecreaseRepeatButton>
                                <Track.Thumb>
                                    <Thumb>
                                        <Thumb.Template>
                                            <ControlTemplate TargetType="Thumb">
                                                <Border x:Name="ThumbBorder" Background="#94A3B8" Opacity="0.42" CornerRadius="3.5"/>
                                                <ControlTemplate.Triggers>
                                                    <Trigger Property="IsMouseOver" Value="True">
                                                        <Setter TargetName="ThumbBorder" Property="Opacity" Value="0.72"/>
                                                    </Trigger>
                                                </ControlTemplate.Triggers>
                                            </ControlTemplate>
                                        </Thumb.Template>
                                    </Thumb>
                                </Track.Thumb>
                                <Track.IncreaseRepeatButton>
                                    <RepeatButton Command="ScrollBar.PageDownCommand" Opacity="0" IsTabStop="False"/>
                                </Track.IncreaseRepeatButton>
                            </Track>
                        </Grid>
                    </ControlTemplate>
                </Setter.Value>
            </Setter>
        </Style>

        <Style x:Key="CardBorder" TargetType="Border">
            <Setter Property="Background" Value="#FFFFFF"/>
            <Setter Property="BorderBrush" Value="#E4E7EC"/>
            <Setter Property="BorderThickness" Value="1"/>
            <Setter Property="CornerRadius" Value="12"/>
            <Setter Property="Effect" Value="{StaticResource CardShadow}"/>
        </Style>

        <Style x:Key="SectionTitle" TargetType="TextBlock">
            <Setter Property="FontSize" Value="14"/>
            <Setter Property="FontWeight" Value="SemiBold"/>
            <Setter Property="Foreground" Value="#0F172A"/>
            <Setter Property="VerticalAlignment" Value="Center"/>
        </Style>

        <Style x:Key="FieldLabel" TargetType="TextBlock">
            <Setter Property="FontSize" Value="12"/>
            <Setter Property="FontWeight" Value="Medium"/>
            <Setter Property="Foreground" Value="#475569"/>
            <Setter Property="Margin" Value="0,0,0,5"/>
        </Style>

        <Style x:Key="PrimaryButton" TargetType="Button">
            <Setter Property="Background" Value="#4F46E5"/>
            <Setter Property="Foreground" Value="#FFFFFF"/>
            <Setter Property="BorderBrush" Value="#4F46E5"/>
            <Setter Property="BorderThickness" Value="1"/>
            <Setter Property="FontSize" Value="13.5"/>
            <Setter Property="FontWeight" Value="SemiBold"/>
            <Setter Property="Height" Value="40"/>
            <Setter Property="Padding" Value="14,0"/>
            <Setter Property="Cursor" Value="Hand"/>
            <Setter Property="Template">
                <Setter.Value>
                    <ControlTemplate TargetType="Button">
                        <Border x:Name="Bd"
                                Background="{TemplateBinding Background}"
                                BorderBrush="{TemplateBinding BorderBrush}"
                                BorderThickness="{TemplateBinding BorderThickness}"
                                CornerRadius="9"
                                Padding="{TemplateBinding Padding}">
                            <ContentPresenter HorizontalAlignment="Center" VerticalAlignment="Center"/>
                        </Border>
                        <ControlTemplate.Triggers>
                            <Trigger Property="IsMouseOver" Value="True">
                                <Setter TargetName="Bd" Property="Background" Value="#4338CA"/>
                                <Setter TargetName="Bd" Property="BorderBrush" Value="#4338CA"/>
                            </Trigger>
                            <Trigger Property="IsPressed" Value="True">
                                <Setter TargetName="Bd" Property="Background" Value="#3730A3"/>
                                <Setter TargetName="Bd" Property="BorderBrush" Value="#3730A3"/>
                            </Trigger>
                            <Trigger Property="IsEnabled" Value="False">
                                <Setter TargetName="Bd" Property="Background" Value="#E2E8F0"/>
                                <Setter TargetName="Bd" Property="BorderBrush" Value="#E2E8F0"/>
                                <Setter Property="Foreground" Value="#94A3B8"/>
                            </Trigger>
                        </ControlTemplate.Triggers>
                    </ControlTemplate>
                </Setter.Value>
            </Setter>
        </Style>

        <Style x:Key="SoftIndigoButton" TargetType="Button">
            <Setter Property="Background" Value="#EEF2FF"/>
            <Setter Property="Foreground" Value="#3730A3"/>
            <Setter Property="BorderBrush" Value="#C7D2FE"/>
            <Setter Property="BorderThickness" Value="1"/>
            <Setter Property="FontSize" Value="13"/>
            <Setter Property="FontWeight" Value="SemiBold"/>
            <Setter Property="Height" Value="36"/>
            <Setter Property="Padding" Value="12,0"/>
            <Setter Property="Cursor" Value="Hand"/>
            <Setter Property="Template">
                <Setter.Value>
                    <ControlTemplate TargetType="Button">
                        <Border x:Name="Bd"
                                Background="{TemplateBinding Background}"
                                BorderBrush="{TemplateBinding BorderBrush}"
                                BorderThickness="{TemplateBinding BorderThickness}"
                                CornerRadius="8"
                                Padding="{TemplateBinding Padding}">
                            <ContentPresenter HorizontalAlignment="Center" VerticalAlignment="Center"/>
                        </Border>
                        <ControlTemplate.Triggers>
                            <Trigger Property="IsMouseOver" Value="True">
                                <Setter TargetName="Bd" Property="Background" Value="#E0E7FF"/>
                                <Setter TargetName="Bd" Property="BorderBrush" Value="#A5B4FC"/>
                            </Trigger>
                            <Trigger Property="IsPressed" Value="True">
                                <Setter TargetName="Bd" Property="Background" Value="#C7D2FE"/>
                            </Trigger>
                            <Trigger Property="IsEnabled" Value="False">
                                <Setter TargetName="Bd" Property="Background" Value="#F1F5F9"/>
                                <Setter TargetName="Bd" Property="BorderBrush" Value="#E2E8F0"/>
                                <Setter Property="Foreground" Value="#94A3B8"/>
                            </Trigger>
                        </ControlTemplate.Triggers>
                    </ControlTemplate>
                </Setter.Value>
            </Setter>
        </Style>

        <Style x:Key="SecondaryButton" TargetType="Button">
            <Setter Property="Background" Value="#FFFFFF"/>
            <Setter Property="Foreground" Value="#334155"/>
            <Setter Property="BorderBrush" Value="#D0D5DD"/>
            <Setter Property="BorderThickness" Value="1"/>
            <Setter Property="FontSize" Value="12.5"/>
            <Setter Property="FontWeight" Value="Medium"/>
            <Setter Property="Height" Value="34"/>
            <Setter Property="Padding" Value="10,0"/>
            <Setter Property="Cursor" Value="Hand"/>
            <Setter Property="Template">
                <Setter.Value>
                    <ControlTemplate TargetType="Button">
                        <Border x:Name="Bd"
                                Background="{TemplateBinding Background}"
                                BorderBrush="{TemplateBinding BorderBrush}"
                                BorderThickness="{TemplateBinding BorderThickness}"
                                CornerRadius="8"
                                Padding="{TemplateBinding Padding}">
                            <ContentPresenter HorizontalAlignment="Center" VerticalAlignment="Center"/>
                        </Border>
                        <ControlTemplate.Triggers>
                            <Trigger Property="IsMouseOver" Value="True">
                                <Setter TargetName="Bd" Property="Background" Value="#F8FAFC"/>
                                <Setter TargetName="Bd" Property="BorderBrush" Value="#94A3B8"/>
                            </Trigger>
                            <Trigger Property="IsPressed" Value="True">
                                <Setter TargetName="Bd" Property="Background" Value="#F1F5F9"/>
                            </Trigger>
                            <Trigger Property="IsEnabled" Value="False">
                                <Setter TargetName="Bd" Property="Background" Value="#F8FAFC"/>
                                <Setter TargetName="Bd" Property="BorderBrush" Value="#E2E8F0"/>
                                <Setter Property="Foreground" Value="#94A3B8"/>
                            </Trigger>
                        </ControlTemplate.Triggers>
                    </ControlTemplate>
                </Setter.Value>
            </Setter>
        </Style>

        <Style x:Key="CompactGhostButton" TargetType="Button" BasedOn="{StaticResource SecondaryButton}">
            <Setter Property="Height" Value="30"/>
            <Setter Property="FontSize" Value="12"/>
            <Setter Property="Padding" Value="10,0"/>
            <Setter Property="BorderBrush" Value="#E2E8F0"/>
        </Style>

        <Style x:Key="DangerSoftButton" TargetType="Button">
            <Setter Property="Background" Value="#FEF2F2"/>
            <Setter Property="Foreground" Value="#B91C1C"/>
            <Setter Property="BorderBrush" Value="#FECACA"/>
            <Setter Property="BorderThickness" Value="1"/>
            <Setter Property="FontSize" Value="12"/>
            <Setter Property="FontWeight" Value="SemiBold"/>
            <Setter Property="Height" Value="30"/>
            <Setter Property="Padding" Value="10,0"/>
            <Setter Property="Cursor" Value="Hand"/>
            <Setter Property="Template">
                <Setter.Value>
                    <ControlTemplate TargetType="Button">
                        <Border x:Name="Bd"
                                Background="{TemplateBinding Background}"
                                BorderBrush="{TemplateBinding BorderBrush}"
                                BorderThickness="{TemplateBinding BorderThickness}"
                                CornerRadius="8"
                                Padding="{TemplateBinding Padding}">
                            <ContentPresenter HorizontalAlignment="Center" VerticalAlignment="Center"/>
                        </Border>
                        <ControlTemplate.Triggers>
                            <Trigger Property="IsMouseOver" Value="True">
                                <Setter TargetName="Bd" Property="Background" Value="#FEE2E2"/>
                                <Setter TargetName="Bd" Property="BorderBrush" Value="#FCA5A5"/>
                            </Trigger>
                            <Trigger Property="IsPressed" Value="True">
                                <Setter TargetName="Bd" Property="Background" Value="#FECACA"/>
                            </Trigger>
                            <Trigger Property="IsEnabled" Value="False">
                                <Setter TargetName="Bd" Property="Background" Value="#F8FAFC"/>
                                <Setter TargetName="Bd" Property="BorderBrush" Value="#E2E8F0"/>
                                <Setter Property="Foreground" Value="#CBD5E1"/>
                            </Trigger>
                        </ControlTemplate.Triggers>
                    </ControlTemplate>
                </Setter.Value>
            </Setter>
        </Style>

        <Style x:Key="SegmentedRadio" TargetType="RadioButton">
            <Setter Property="Foreground" Value="#64748B"/>
            <Setter Property="FontSize" Value="12.5"/>
            <Setter Property="FontWeight" Value="Medium"/>
            <Setter Property="Cursor" Value="Hand"/>
            <Setter Property="Padding" Value="12,5"/>
            <Setter Property="Template">
                <Setter.Value>
                    <ControlTemplate TargetType="RadioButton">
                        <Border x:Name="Bd"
                                Background="Transparent"
                                CornerRadius="6"
                                Padding="{TemplateBinding Padding}">
                            <ContentPresenter HorizontalAlignment="Center" VerticalAlignment="Center"/>
                        </Border>
                        <ControlTemplate.Triggers>
                            <Trigger Property="IsMouseOver" Value="True">
                                <Setter Property="Foreground" Value="#1E293B"/>
                            </Trigger>
                            <Trigger Property="IsChecked" Value="True">
                                <Setter TargetName="Bd" Property="Background" Value="#FFFFFF"/>
                                <Setter TargetName="Bd" Property="Effect" Value="{StaticResource PillShadow}"/>
                                <Setter Property="Foreground" Value="#4338CA"/>
                                <Setter Property="FontWeight" Value="SemiBold"/>
                            </Trigger>
                        </ControlTemplate.Triggers>
                    </ControlTemplate>
                </Setter.Value>
            </Setter>
        </Style>

        <Style x:Key="CleanTextBox" TargetType="TextBox">
            <Setter Property="Height" Value="32"/>
            <Setter Property="Background" Value="#FFFFFF"/>
            <Setter Property="Foreground" Value="#0F172A"/>
            <Setter Property="BorderBrush" Value="#D0D5DD"/>
            <Setter Property="BorderThickness" Value="1"/>
            <Setter Property="FontSize" Value="12"/>
            <Setter Property="Padding" Value="8,0"/>
            <Setter Property="VerticalContentAlignment" Value="Center"/>
            <Setter Property="Template">
                <Setter.Value>
                    <ControlTemplate TargetType="TextBox">
                        <Border x:Name="Bd"
                                Background="{TemplateBinding Background}"
                                BorderBrush="{TemplateBinding BorderBrush}"
                                BorderThickness="{TemplateBinding BorderThickness}"
                                CornerRadius="7">
                            <ScrollViewer x:Name="PART_ContentHost" Margin="2,0" VerticalAlignment="Center"/>
                        </Border>
                        <ControlTemplate.Triggers>
                            <Trigger Property="IsKeyboardFocused" Value="True">
                                <Setter TargetName="Bd" Property="BorderBrush" Value="#4F46E5"/>
                            </Trigger>
                            <Trigger Property="IsEnabled" Value="False">
                                <Setter TargetName="Bd" Property="Background" Value="#F8FAFC"/>
                                <Setter TargetName="Bd" Property="BorderBrush" Value="#E2E8F0"/>
                                <Setter Property="Foreground" Value="#94A3B8"/>
                            </Trigger>
                        </ControlTemplate.Triggers>
                    </ControlTemplate>
                </Setter.Value>
            </Setter>
        </Style>

        <Style x:Key="CleanCheckBox" TargetType="CheckBox">
            <Setter Property="Foreground" Value="#334155"/>
            <Setter Property="FontSize" Value="12.5"/>
            <Setter Property="Cursor" Value="Hand"/>
            <Setter Property="VerticalContentAlignment" Value="Center"/>
            <Setter Property="Template">
                <Setter.Value>
                    <ControlTemplate TargetType="CheckBox">
                        <StackPanel Orientation="Horizontal" VerticalAlignment="Center">
                            <Border x:Name="Box"
                                    Width="16" Height="16"
                                    CornerRadius="4"
                                    Background="#FFFFFF"
                                    BorderBrush="#CBD5E1"
                                    BorderThickness="1.3"
                                    VerticalAlignment="Center">
                                <Path x:Name="CheckMark"
                                      Data="M 3,8.2 L 6.3,11.3 L 12.6,4.5"
                                      Stroke="#FFFFFF"
                                      StrokeThickness="1.8"
                                      StrokeStartLineCap="Round"
                                      StrokeEndLineCap="Round"
                                      StrokeLineJoin="Round"
                                      Visibility="Collapsed"/>
                            </Border>
                            <ContentPresenter Margin="7,0,0,0" VerticalAlignment="Center"/>
                        </StackPanel>
                        <ControlTemplate.Triggers>
                            <Trigger Property="IsChecked" Value="True">
                                <Setter TargetName="Box" Property="Background" Value="#4F46E5"/>
                                <Setter TargetName="Box" Property="BorderBrush" Value="#4F46E5"/>
                                <Setter TargetName="CheckMark" Property="Visibility" Value="Visible"/>
                            </Trigger>
                            <Trigger Property="IsMouseOver" Value="True">
                                <Setter TargetName="Box" Property="BorderBrush" Value="#6366F1"/>
                            </Trigger>
                            <Trigger Property="IsEnabled" Value="False">
                                <Setter Property="Opacity" Value="0.55"/>
                            </Trigger>
                        </ControlTemplate.Triggers>
                    </ControlTemplate>
                </Setter.Value>
            </Setter>
        </Style>
    </Window.Resources>

    <Grid>
        <Grid.RowDefinitions>
            <RowDefinition Height="64"/>
            <RowDefinition Height="*"/>
        </Grid.RowDefinitions>

        <!-- 顶部标题栏 -->
        <Border Grid.Row="0" Background="#FFFFFF" BorderBrush="#E4E7EC" BorderThickness="0,0,0,1" Padding="20,0">
            <Grid>
                <Grid.ColumnDefinitions>
                    <ColumnDefinition Width="*"/>
                    <ColumnDefinition Width="Auto"/>
                </Grid.ColumnDefinitions>

                <!-- 左侧品牌与仓库信息 -->
                <StackPanel Grid.Column="0" Orientation="Horizontal" VerticalAlignment="Center">
                    <Border Width="36" Height="36" CornerRadius="10" Margin="0,0,12,0">
                        <Border.Background>
                            <LinearGradientBrush StartPoint="0,0" EndPoint="1,1">
                                <GradientStop Color="#4F46E5" Offset="0"/>
                                <GradientStop Color="#6366F1" Offset="0.55"/>
                                <GradientStop Color="#7C3AED" Offset="1"/>
                            </LinearGradientBrush>
                        </Border.Background>
                        <Canvas Width="36" Height="36">
                            <Rectangle Canvas.Left="7" Canvas.Top="14" Width="3" Height="8" RadiusX="1.5" RadiusY="1.5" Fill="#FFFFFF" Opacity="0.88"/>
                            <Rectangle Canvas.Left="12" Canvas.Top="10" Width="3" Height="16" RadiusX="1.5" RadiusY="1.5" Fill="#FFFFFF"/>
                            <Rectangle Canvas.Left="17" Canvas.Top="7" Width="3" Height="22" RadiusX="1.5" RadiusY="1.5" Fill="#FFFFFF"/>
                            <Rectangle Canvas.Left="22" Canvas.Top="11" Width="3" Height="14" RadiusX="1.5" RadiusY="1.5" Fill="#FFFFFF"/>
                            <Rectangle Canvas.Left="27" Canvas.Top="15" Width="3" Height="6" RadiusX="1.5" RadiusY="1.5" Fill="#FFFFFF" Opacity="0.88"/>
                        </Canvas>
                    </Border>
                    <StackPanel VerticalAlignment="Center">
                        <StackPanel Orientation="Horizontal" VerticalAlignment="Center">
                            <TextBlock Text="ASCliper 管理台" FontSize="15.5" FontWeight="SemiBold" Foreground="#0F172A"/>
                            <Border Background="#EEF2FF" BorderBrush="#C7D2FE" BorderThickness="1" CornerRadius="10" Padding="7,1" Margin="8,0,0,0" VerticalAlignment="Center">
                                <TextBlock x:Name="TxtSdkBadge" Text=".NET SDK" FontSize="11" FontWeight="Medium" Foreground="#4338CA"/>
                            </Border>
                        </StackPanel>
                        <TextBlock x:Name="TxtRepoPath" Text="" FontSize="11.5" Foreground="#64748B" Margin="0,2,0,0" TextTrimming="CharacterEllipsis" MaxWidth="520"/>
                    </StackPanel>
                </StackPanel>

                <!-- 右侧进程状态与快捷目录 -->
                <StackPanel Grid.Column="1" Orientation="Horizontal" VerticalAlignment="Center">
                    <Border x:Name="AppStatusPill" Background="#F1F5F9" BorderBrush="#E2E8F0" BorderThickness="1" CornerRadius="14" Padding="10,4" Margin="0,0,8,0" VerticalAlignment="Center">
                        <StackPanel Orientation="Horizontal" VerticalAlignment="Center">
                            <Ellipse x:Name="AppStatusDot" Width="7" Height="7" Fill="#94A3B8" Margin="0,0,6,0" VerticalAlignment="Center"/>
                            <TextBlock x:Name="TxtAppStatus" Text="ASCliper 未运行" FontSize="12" FontWeight="Medium" Foreground="#475569"/>
                        </StackPanel>
                    </Border>
                    <Button x:Name="BtnKillApp" Content="结束进程" Style="{StaticResource DangerSoftButton}" IsEnabled="False" Margin="0,0,10,0"/>
                    <Border Width="1" Height="18" Background="#E2E8F0" Margin="0,0,10,0"/>
                    <Button x:Name="BtnOpenRepo" Content="打开仓库" Style="{StaticResource CompactGhostButton}" Margin="0,0,6,0"/>
                    <Button x:Name="BtnOpenDistTop" Content="打开 dist" Style="{StaticResource CompactGhostButton}"/>
                </StackPanel>
            </Grid>
        </Border>

        <!-- 主体两栏工作区 -->
        <Grid Grid.Row="1" Margin="18,14,18,16">
            <Grid.ColumnDefinitions>
                <ColumnDefinition Width="432"/>
                <ColumnDefinition Width="16"/>
                <ColumnDefinition Width="*"/>
            </Grid.ColumnDefinitions>

            <!-- 左栏：编译启动 / 打包发布 / 快捷工具 -->
            <ScrollViewer Grid.Column="0" VerticalScrollBarVisibility="Auto" HorizontalScrollBarVisibility="Disabled">
                <StackPanel>
                    <!-- 卡片 1：编译与启动 -->
                    <Border Style="{StaticResource CardBorder}" Padding="15,12,15,13" Margin="0,0,0,11">
                        <StackPanel>
                            <Grid Margin="0,0,0,9">
                                <TextBlock Text="编译与启动" Style="{StaticResource SectionTitle}"/>
                                <Border HorizontalAlignment="Right" Background="#F1F5F9" CornerRadius="8" Padding="3">
                                    <StackPanel Orientation="Horizontal">
                                        <RadioButton x:Name="RbConfigNative" GroupName="BuildConfig" Content="Native AOT" Style="{StaticResource SegmentedRadio}" Padding="10,5" IsChecked="True"/>
                                        <RadioButton x:Name="RbConfigRelease" GroupName="BuildConfig" Content="Release" Style="{StaticResource SegmentedRadio}" Padding="10,5"/>
                                        <RadioButton x:Name="RbConfigDebug" GroupName="BuildConfig" Content="Debug" Style="{StaticResource SegmentedRadio}" Padding="10,5"/>
                                    </StackPanel>
                                </Border>
                            </Grid>

                            <CheckBox x:Name="ChkAutoStop"
                                      Content="编译或启动前自动关闭运行中的 ASCliper"
                                      Style="{StaticResource CleanCheckBox}"
                                      IsChecked="True"
                                      Margin="0,0,0,10"/>

                            <Button x:Name="BtnBuildAndRun" Style="{StaticResource PrimaryButton}" Height="38" Margin="0,0,0,8">
                                <StackPanel Orientation="Horizontal" VerticalAlignment="Center">
                                    <Path Data="M 0,0 L 9,5.5 L 0,11 Z" Fill="#FFFFFF" Margin="0,0,8,0" VerticalAlignment="Center"/>
                                    <TextBlock x:Name="TxtBuildAndRunLabel" Text="编译并启动 ASCliper (Native AOT)" VerticalAlignment="Center"/>
                                </StackPanel>
                            </Button>

                            <UniformGrid Columns="2" Rows="2">
                                <Button x:Name="BtnLaunchOnly" Content="直接启动程序" Style="{StaticResource SoftIndigoButton}" Height="32" Margin="0,0,5,5"/>
                                <Button x:Name="BtnBuildOnly" Content="仅编译程序" Style="{StaticResource SecondaryButton}" Height="32" Margin="5,0,0,5"/>
                                <Button x:Name="BtnRunTests" Content="运行单元测试" Style="{StaticResource SecondaryButton}" Height="32" Margin="0,2,5,0"/>
                                <Button x:Name="BtnCleanBuild" Content="清理构建缓存" Style="{StaticResource SecondaryButton}" Height="32" Margin="5,2,0,0"/>
                            </UniformGrid>
                        </StackPanel>
                    </Border>

                    <!-- 卡片 2：打包便携版 -->
                    <Border Style="{StaticResource CardBorder}" Padding="15,12,15,13" Margin="0,0,0,11">
                        <StackPanel>
                            <Grid Margin="0,0,0,9">
                                <TextBlock Text="打包便携版" Style="{StaticResource SectionTitle}"/>
                                <Border HorizontalAlignment="Right" Background="#EEF2FF" BorderBrush="#C7D2FE" BorderThickness="1" CornerRadius="10" Padding="8,2">
                                    <TextBlock x:Name="TxtPackageModeBadge" Text="Native AOT · win-x64" FontSize="11" FontWeight="Medium" Foreground="#4338CA"/>
                                </Border>
                            </Grid>

                            <Border Background="#F1F5F9" CornerRadius="8" Padding="3" Margin="0,0,0,10">
                                <UniformGrid Columns="2">
                                    <RadioButton x:Name="RbEditionFull" GroupName="Edition" Content="Full (含 CUDA)" Style="{StaticResource SegmentedRadio}" IsChecked="True"/>
                                    <RadioButton x:Name="RbEditionUniversal" GroupName="Edition" Content="Universal (通用精简)" Style="{StaticResource SegmentedRadio}"/>
                                </UniformGrid>
                            </Border>

                            <UniformGrid Columns="2" Rows="2" Margin="0,0,0,10">
                                <CheckBox x:Name="ChkNativeAot" Content="Native AOT 原生编译" Style="{StaticResource CleanCheckBox}" IsChecked="True" Margin="0,0,6,6" ToolTip="编译为独立本地机器码，启动更快且无需 .NET 运行时"/>
                                <CheckBox x:Name="ChkSelfContained" Content="独立自包含 (.NET)" Style="{StaticResource CleanCheckBox}" IsChecked="True" Margin="4,0,0,6" ToolTip="非 Native AOT 模式下打包内含 .NET 10 运行时"/>
                                <CheckBox x:Name="ChkCreateZip" Content="生成 ZIP + SHA256" Style="{StaticResource CleanCheckBox}" IsChecked="True" Margin="0,0,6,0" ToolTip="同时生成 .zip 压缩包与 .sha256 校验文件"/>
                                <CheckBox x:Name="ChkSkipCli" Content="跳过 CLI 工具" Style="{StaticResource CleanCheckBox}" IsChecked="False" Margin="4,0,0,0" ToolTip="不打包 ASCliper.Cli.exe 命令行程序"/>
                            </UniformGrid>

                            <TextBlock Text="内置 FFmpeg（可选，自动附带 Shared 动态库）" Style="{StaticResource FieldLabel}"/>
                            <Grid Margin="0,0,0,8">
                                <Grid.ColumnDefinitions>
                                    <ColumnDefinition Width="*"/>
                                    <ColumnDefinition Width="Auto"/>
                                    <ColumnDefinition Width="Auto"/>
                                    <ColumnDefinition Width="Auto"/>
                                </Grid.ColumnDefinitions>
                                <TextBox x:Name="TxtFfmpegPath" Grid.Column="0" Style="{StaticResource CleanTextBox}" ToolTip="可填写 ffmpeg.exe 文件或目录路径，留空则不内置"/>
                                <Button x:Name="BtnAutoFfmpeg" Grid.Column="1" Content="检测" Style="{StaticResource CompactGhostButton}" Height="32" Margin="6,0,0,0" ToolTip="自动检测项目或系统 PATH 中的 ffmpeg.exe"/>
                                <Button x:Name="BtnBrowseFfmpeg" Grid.Column="2" Content="浏览" Style="{StaticResource CompactGhostButton}" Height="32" Margin="5,0,0,0"/>
                                <Button x:Name="BtnClearFfmpeg" Grid.Column="3" Content="×" Style="{StaticResource CompactGhostButton}" Height="32" Width="30" Padding="0" Margin="5,0,0,0" ToolTip="清空路径"/>
                            </Grid>

                            <TextBlock x:Name="LblCudaDir" Text="CUDA 12 运行库目录（可选，仅 Full 版生效）" Style="{StaticResource FieldLabel}"/>
                            <Grid Margin="0,0,0,11">
                                <Grid.ColumnDefinitions>
                                    <ColumnDefinition Width="*"/>
                                    <ColumnDefinition Width="Auto"/>
                                    <ColumnDefinition Width="Auto"/>
                                </Grid.ColumnDefinitions>
                                <TextBox x:Name="TxtCudaDir" Grid.Column="0" Style="{StaticResource CleanTextBox}" ToolTip="可选：包含 cublas64_12.dll / cudnn64_9.dll 等侧载运行库的目录"/>
                                <Button x:Name="BtnBrowseCuda" Grid.Column="1" Content="浏览" Style="{StaticResource CompactGhostButton}" Height="32" Margin="6,0,0,0"/>
                                <Button x:Name="BtnClearCuda" Grid.Column="2" Content="×" Style="{StaticResource CompactGhostButton}" Height="32" Width="30" Padding="0" Margin="5,0,0,0" ToolTip="清空目录"/>
                            </Grid>

                            <Grid>
                                <Grid.ColumnDefinitions>
                                    <ColumnDefinition Width="*"/>
                                    <ColumnDefinition Width="Auto"/>
                                </Grid.ColumnDefinitions>
                                <Button x:Name="BtnPackagePortable" Grid.Column="0" Content="一键打包便携版" Style="{StaticResource SoftIndigoButton}" Height="36"/>
                                <Button x:Name="BtnOpenDistCard" Grid.Column="1" Content="打开 dist" Style="{StaticResource SecondaryButton}" Height="36" Padding="14,0" Margin="8,0,0,0"/>
                            </Grid>
                        </StackPanel>
                    </Border>

                    <!-- 卡片 3：诊断与常用目录 -->
                    <Border Style="{StaticResource CardBorder}" Padding="15,12,15,13">
                        <StackPanel>
                            <TextBlock Text="诊断与常用目录" Style="{StaticResource SectionTitle}" Margin="0,0,0,9"/>
                            <UniformGrid Columns="2" Rows="2">
                                <Button x:Name="BtnDoctor" Content="环境体检 (Doctor)" Style="{StaticResource SecondaryButton}" Height="32" Margin="0,0,5,5"/>
                                <Button x:Name="BtnListModels" Content="模型状态 (Models)" Style="{StaticResource SecondaryButton}" Height="32" Margin="5,0,0,5"/>
                                <Button x:Name="BtnOpenModels" Content="打开 models 目录" Style="{StaticResource SecondaryButton}" Height="32" Margin="0,2,5,0"/>
                                <Button x:Name="BtnOpenOutput" Content="打开 output 目录" Style="{StaticResource SecondaryButton}" Height="32" Margin="5,2,0,0"/>
                            </UniformGrid>
                        </StackPanel>
                    </Border>
                </StackPanel>
            </ScrollViewer>

            <!-- 右栏：实时执行日志终端 -->
            <Border Grid.Column="2" Style="{StaticResource CardBorder}">
                <Grid>
                    <Grid.RowDefinitions>
                        <RowDefinition Height="48"/>
                        <RowDefinition Height="*"/>
                        <RowDefinition Height="34"/>
                    </Grid.RowDefinitions>

                    <!-- 终端顶栏 -->
                    <Border Grid.Row="0" BorderBrush="#E4E7EC" BorderThickness="0,0,0,1" Padding="16,0">
                        <Grid>
                            <StackPanel Orientation="Horizontal" VerticalAlignment="Center">
                                <TextBlock Text="实时日志" Style="{StaticResource SectionTitle}" Margin="0,0,10,0"/>
                                <Border x:Name="TaskStatusPill" Background="#F1F5F9" BorderBrush="#E2E8F0" BorderThickness="1" CornerRadius="11" Padding="9,2.5" VerticalAlignment="Center">
                                    <StackPanel Orientation="Horizontal" VerticalAlignment="Center">
                                        <Ellipse x:Name="TaskStatusDot" Width="7" Height="7" Fill="#94A3B8" Margin="0,0,6,0" VerticalAlignment="Center"/>
                                        <TextBlock x:Name="TxtTaskStatus" Text="空闲" FontSize="11.5" FontWeight="Medium" Foreground="#475569"/>
                                    </StackPanel>
                                </Border>
                            </StackPanel>

                            <StackPanel Orientation="Horizontal" HorizontalAlignment="Right" VerticalAlignment="Center">
                                <Button x:Name="BtnStopTask" Content="停止任务" Style="{StaticResource DangerSoftButton}" Height="28" IsEnabled="False" Margin="0,0,8,0"/>
                                <Button x:Name="BtnCopyLog" Content="复制日志" Style="{StaticResource CompactGhostButton}" Height="28" Margin="0,0,6,0"/>
                                <Button x:Name="BtnClearLog" Content="清空" Style="{StaticResource CompactGhostButton}" Height="28"/>
                            </StackPanel>
                        </Grid>
                    </Border>

                    <!-- 终端正文 -->
                    <TextBox x:Name="TxtLog"
                             Grid.Row="1"
                             Background="#0F172A"
                             Foreground="#E2E8F0"
                             CaretBrush="#818CF8"
                             SelectionBrush="#4F46E5"
                             BorderThickness="0"
                             Padding="14,12"
                             IsReadOnly="True"
                             AcceptsReturn="True"
                             TextWrapping="Wrap"
                             VerticalScrollBarVisibility="Auto"
                             HorizontalScrollBarVisibility="Disabled"
                             TextOptions.TextFormattingMode="Ideal"
                             FontFamily="Cascadia Code, Consolas, Microsoft YaHei UI"
                             FontSize="12.5"/>

                    <!-- 底部命令与产物预览条 -->
                    <Border Grid.Row="2" Background="#F8FAFC" BorderBrush="#E4E7EC" BorderThickness="0,1,0,0" CornerRadius="0,0,12,12" Padding="14,0">
                        <Grid>
                            <Grid.ColumnDefinitions>
                                <ColumnDefinition Width="Auto"/>
                                <ColumnDefinition Width="*"/>
                                <ColumnDefinition Width="Auto"/>
                            </Grid.ColumnDefinitions>
                            <TextBlock Grid.Column="0" Text="命令" FontSize="11" FontWeight="SemiBold" Foreground="#64748B" VerticalAlignment="Center" Margin="0,0,8,0"/>
                            <TextBlock x:Name="TxtCommandPreview" Grid.Column="1" Text="等待操作..." FontFamily="Cascadia Code, Consolas, Microsoft YaHei UI" FontSize="11.5" Foreground="#334155" VerticalAlignment="Center" TextTrimming="CharacterEllipsis"/>
                            <TextBlock x:Name="TxtPackageTargetHint" Grid.Column="2" Text="" FontSize="11" Foreground="#64748B" VerticalAlignment="Center" Margin="12,0,0,0"/>
                        </Grid>
                    </Border>
                </Grid>
            </Border>
        </Grid>
    </Grid>
</Window>
'@

$reader = New-Object System.Xml.XmlNodeReader $xaml
$window = [Windows.Markup.XamlReader]::Load($reader)

if (Test-Path $iconPath) {
    try {
        $window.Icon = [System.Windows.Media.Imaging.BitmapFrame]::Create([System.Uri]::new($iconPath))
    } catch { }
}

# 绑定控件引用
$controls = @{}
foreach ($name in @(
    "TxtSdkBadge", "TxtRepoPath", "AppStatusPill", "AppStatusDot", "TxtAppStatus", "BtnKillApp",
    "BtnOpenRepo", "BtnOpenDistTop", "RbConfigNative", "RbConfigDebug", "RbConfigRelease", "ChkAutoStop",
    "BtnBuildAndRun", "TxtBuildAndRunLabel", "BtnLaunchOnly", "BtnBuildOnly", "BtnRunTests", "BtnCleanBuild",
    "TxtPackageModeBadge", "RbEditionFull", "RbEditionUniversal", "ChkNativeAot", "ChkSelfContained", "ChkCreateZip", "ChkSkipCli",
    "TxtFfmpegPath", "BtnAutoFfmpeg", "BtnBrowseFfmpeg", "BtnClearFfmpeg",
    "LblCudaDir", "TxtCudaDir", "BtnBrowseCuda", "BtnClearCuda",
    "BtnPackagePortable", "BtnOpenDistCard",
    "BtnDoctor", "BtnListModels", "BtnOpenModels", "BtnOpenOutput",
    "TaskStatusPill", "TaskStatusDot", "TxtTaskStatus", "BtnStopTask", "BtnCopyLog", "BtnClearLog",
    "TxtLog", "TxtCommandPreview", "TxtPackageTargetHint"
)) {
    $controls[$name] = $window.FindName($name)
}

# -----------------------------------------------------------------------------
# 状态与辅助函数
# -----------------------------------------------------------------------------
$runner = New-Object AscliperManager.TaskRunner
$script:isTaskActive = $false
$script:currentTaskName = ""
$script:onTaskCompleted = $null
$script:logBuffer = New-Object System.Text.StringBuilder
$script:brushConverter = New-Object System.Windows.Media.BrushConverter

function Get-Brush([string]$hex) {
    return $script:brushConverter.ConvertFromString($hex)
}

function Get-SelectedBuildMode {
    if ($controls["RbConfigNative"].IsChecked) { return "Native" }
    if ($controls["RbConfigRelease"].IsChecked) { return "Release" }
    return "Debug"
}

function Get-SelectedEdition {
    if ($controls["RbEditionUniversal"].IsChecked) { return "Universal" }
    return "Full"
}

function Append-Log([string]$text) {
    if ($null -eq $text) { return }
    [void]$script:logBuffer.AppendLine($text)
    if ($script:logBuffer.Length -gt 280000) {
        $trimCount = $script:logBuffer.Length - 220000
        [void]$script:logBuffer.Remove(0, $trimCount)
    }
    $controls["TxtLog"].Text = $script:logBuffer.ToString()
    $controls["TxtLog"].ScrollToEnd()
}

function Append-LogHeader([string]$title, [string]$cmdDisplay) {
    $stamp = (Get-Date).ToString("HH:mm:ss")
    if ($script:logBuffer.Length -gt 0) {
        [void]$script:logBuffer.AppendLine("")
    }
    Append-Log ("[{0}] ▶ {1}" -f $stamp, $title)
    if (-not [string]::IsNullOrWhiteSpace($cmdDisplay)) {
        Append-Log ("         $ {0}" -f $cmdDisplay)
    }
}

function Set-TaskBadge([string]$state, [string]$text) {
    $pill = $controls["TaskStatusPill"]
    $dot = $controls["TaskStatusDot"]
    $lbl = $controls["TxtTaskStatus"]
    $lbl.Text = $text
    switch ($state) {
        "running" {
            $pill.Background = Get-Brush "#EEF2FF"
            $pill.BorderBrush = Get-Brush "#C7D2FE"
            $dot.Fill = Get-Brush "#4F46E5"
            $lbl.Foreground = Get-Brush "#3730A3"
        }
        "success" {
            $pill.Background = Get-Brush "#ECFDF5"
            $pill.BorderBrush = Get-Brush "#A7F3D0"
            $dot.Fill = Get-Brush "#10B981"
            $lbl.Foreground = Get-Brush "#047857"
        }
        "error" {
            $pill.Background = Get-Brush "#FEF2F2"
            $pill.BorderBrush = Get-Brush "#FECACA"
            $dot.Fill = Get-Brush "#EF4444"
            $lbl.Foreground = Get-Brush "#B91C1C"
        }
        "stopped" {
            $pill.Background = Get-Brush "#FFFBEB"
            $pill.BorderBrush = Get-Brush "#FDE68A"
            $dot.Fill = Get-Brush "#F59E0B"
            $lbl.Foreground = Get-Brush "#B45309"
        }
        default {
            $pill.Background = Get-Brush "#F1F5F9"
            $pill.BorderBrush = Get-Brush "#E2E8F0"
            $dot.Fill = Get-Brush "#94A3B8"
            $lbl.Foreground = Get-Brush "#475569"
        }
    }
}

function Set-TaskButtonsEnabled([bool]$enabled) {
    foreach ($btnName in @(
        "BtnBuildAndRun", "BtnLaunchOnly", "BtnBuildOnly", "BtnRunTests",
        "BtnCleanBuild", "BtnPackagePortable", "BtnDoctor", "BtnListModels"
    )) {
        $controls[$btnName].IsEnabled = $enabled
    }
    $controls["BtnStopTask"].IsEnabled = (-not $enabled)
}

function Update-DynamicLabels {
    $mode = Get-SelectedBuildMode
    $modeLabel = if ($mode -eq "Native") { "Native AOT" } else { $mode }
    $controls["TxtBuildAndRunLabel"].Text = "编译并启动 ASCliper ($modeLabel)"

    $edition = Get-SelectedEdition
    $isFull = ($edition -eq "Full")
    $controls["TxtCudaDir"].IsEnabled = $isFull
    $controls["BtnBrowseCuda"].IsEnabled = $isFull
    $controls["BtnClearCuda"].IsEnabled = $isFull
    $controls["LblCudaDir"].Opacity = if ($isFull) { 1.0 } else { 0.5 }

    $isNativePkg = [bool]$controls["ChkNativeAot"].IsChecked
    $controls["ChkSelfContained"].IsEnabled = (-not $isNativePkg)
    $controls["TxtPackageModeBadge"].Text = if ($isNativePkg) { "Native AOT · win-x64" } else { "Release JIT · win-x64" }

    $modeSuffix = if ($isNativePkg) { "native" } elseif ($controls["ChkSelfContained"].IsChecked) { "standalone" } else { "fx" }
    $targetName = "dist\ASCliper-$($edition.ToLowerInvariant())-win-x64-$modeSuffix"
    $controls["TxtPackageTargetHint"].Text = "打包产物：$targetName"
    $controls["TxtPackageTargetHint"].ToolTip = Join-Path $repoRoot $targetName
}

function Refresh-AppProcessStatus {
    $procs = @(Get-RepoRunningAscliperProcesses)
    $pill = $controls["AppStatusPill"]
    $dot = $controls["AppStatusDot"]
    $lbl = $controls["TxtAppStatus"]
    $btnKill = $controls["BtnKillApp"]

    if ($procs.Count -gt 0) {
        $appProc = $procs | Where-Object { $_.ProcessName -eq "ASCliper.App" } | Select-Object -First 1
        if ($null -ne $appProc) {
            $lbl.Text = "ASCliper 运行中 (PID $($appProc.Id))"
        } else {
            $lbl.Text = "Worker 运行中 ($($procs.Count))"
        }
        $pill.Background = Get-Brush "#ECFDF5"
        $pill.BorderBrush = Get-Brush "#A7F3D0"
        $dot.Fill = Get-Brush "#10B981"
        $lbl.Foreground = Get-Brush "#047857"
        $btnKill.IsEnabled = $true
    } else {
        $lbl.Text = "ASCliper 未运行"
        $pill.Background = Get-Brush "#F1F5F9"
        $pill.BorderBrush = Get-Brush "#E2E8F0"
        $dot.Fill = Get-Brush "#94A3B8"
        $lbl.Foreground = Get-Brush "#475569"
        $btnKill.IsEnabled = $false
    }
}

function Launch-AscliperApp([string]$mode) {
    if ($mode -eq "Native") {
        $appDir = $nativeRunDir
        $label = "Native AOT"
    } else {
        $appDir = Join-Path $repoRoot ("src\ASCliper.App\bin\{0}\net10.0" -f $mode)
        $label = $mode
    }
    $appExe = Join-Path $appDir "ASCliper.App.exe"
    if (-not (Test-Path $appExe)) {
        Append-Log "[提示] 未找到已编译程序：$appExe"
        return $false
    }

    if ($controls["ChkAutoStop"].IsChecked) {
        [void](Stop-RepoAscliperProcesses { param($m) Append-Log "         $m" })
    }

    $proc = Start-Process -FilePath $appExe -WorkingDirectory $appDir -PassThru
    Append-Log ("[{0}] ✓ 已启动 ASCliper.App ({1})，PID = {2}" -f (Get-Date).ToString("HH:mm:ss"), $label, $proc.Id)
    $controls["TxtCommandPreview"].Text = $appExe
    $controls["TxtCommandPreview"].ToolTip = $appExe
    Refresh-AppProcessStatus
    return $true
}

function Start-NativeBuildTask([bool]$includeCli, [scriptblock]$onSuccess) {
    if (-not (Test-Path $buildNativeScriptPath)) {
        Append-Log "[ERR] 未找到 Native 编译脚本：$buildNativeScriptPath"
        return
    }
    $psCallParts = @("& '$(Escape-PsSingleQuoted $buildNativeScriptPath)'", "-Configuration 'Release'")
    $displayParts = @(".\scripts\Build-Native.ps1", "-Configuration Release")
    if ($includeCli) {
        $psCallParts += "-IncludeCli"
        $displayParts += "-IncludeCli"
    }
    $ffmpegPath = $controls["TxtFfmpegPath"].Text.Trim()
    if (-not [string]::IsNullOrWhiteSpace($ffmpegPath) -and (Test-Path $ffmpegPath)) {
        $psCallParts += "-FfmpegPath '$(Escape-PsSingleQuoted $ffmpegPath)'"
    }
    $invokeExpr = $psCallParts -join " "
    $wrappedCommand = "[Console]::OutputEncoding = [System.Text.Encoding]::UTF8; `$OutputEncoding = [System.Text.Encoding]::UTF8; try { $invokeExpr; exit 0 } catch { [Console]::Error.WriteLine(`$_.Exception.Message); exit 1 }"
    $encodedCommand = [Convert]::ToBase64String([System.Text.Encoding]::Unicode.GetBytes($wrappedCommand))

    $title = if ($null -ne $onSuccess) { "Native AOT 编译并启动 ASCliper" } else { "Native AOT 编译程序" }
    Start-BackgroundTask `
        -TaskName $title `
        -FileName "powershell.exe" `
        -Arguments "-NoProfile -ExecutionPolicy Bypass -EncodedCommand $encodedCommand" `
        -DisplayCommand ($displayParts -join " ") `
        -OnSuccess $onSuccess
}

function Start-BackgroundTask {
    param(
        [string]$TaskName,
        [string]$FileName,
        [string]$Arguments,
        [string]$DisplayCommand = "",
        [scriptblock]$OnSuccess = $null
    )

    if ($script:isTaskActive) {
        Append-Log "[提示] 当前已有任务正在执行，请等待完成或先点击「停止任务」。"
        return
    }

    $shownCmd = if ([string]::IsNullOrWhiteSpace($DisplayCommand)) { "$FileName $Arguments".Trim() } else { $DisplayCommand }
    $controls["TxtCommandPreview"].Text = $shownCmd
    $controls["TxtCommandPreview"].ToolTip = $shownCmd
    Append-LogHeader -title $TaskName -cmdDisplay $shownCmd

    $script:currentTaskName = $TaskName
    $script:onTaskCompleted = $OnSuccess
    $script:isTaskActive = $true
    Set-TaskButtonsEnabled $false
    Set-TaskBadge "running" "执行中 · 00:00"

    try {
        $runner.Start($FileName, $Arguments, $repoRoot)
    } catch {
        $script:isTaskActive = $false
        Set-TaskButtonsEnabled $true
        Set-TaskBadge "error" "启动失败"
        Append-Log ("[ERR] 启动命令失败：{0}" -f $_.Exception.Message)
    }
}

# -----------------------------------------------------------------------------
# 定时器：45ms 拉取输出队列 + 1.5s 刷新 ASCliper 运行状态
# -----------------------------------------------------------------------------
$pollTimer = New-Object System.Windows.Threading.DispatcherTimer
$pollTimer.Interval = [TimeSpan]::FromMilliseconds(45)
$pollTimer.Add_Tick({
    $batch = $runner.DrainLines(120)
    if ($batch.Length -gt 0) {
        foreach ($line in $batch) {
            [void]$script:logBuffer.AppendLine($line)
        }
        if ($script:logBuffer.Length -gt 280000) {
            $trimCount = $script:logBuffer.Length - 220000
            [void]$script:logBuffer.Remove(0, $trimCount)
        }
        $controls["TxtLog"].Text = $script:logBuffer.ToString()
        $controls["TxtLog"].ScrollToEnd()
    }

    if ($script:isTaskActive) {
        $elapsed = $runner.Elapsed
        if ($runner.IsRunning) {
            $controls["TxtTaskStatus"].Text = ("执行中 · {0:mm\:ss}" -f $elapsed)
        } else {
            # 再排空一次尾部残留输出
            $tail = $runner.DrainLines(500)
            if ($tail.Length -gt 0) {
                foreach ($line in $tail) {
                    [void]$script:logBuffer.AppendLine($line)
                }
                $controls["TxtLog"].Text = $script:logBuffer.ToString()
                $controls["TxtLog"].ScrollToEnd()
            }

            $script:isTaskActive = $false
            Set-TaskButtonsEnabled $true
            $secText = "{0:0.0}s" -f $elapsed.TotalSeconds
            $stamp = (Get-Date).ToString("HH:mm:ss")

            if ($runner.WasCancelled) {
                Set-TaskBadge "stopped" "已停止 · $secText"
                Append-Log ("[{0}] ■ 任务「{1}」已被用户停止（耗时 {2}）。" -f $stamp, $script:currentTaskName, $secText)
            } elseif ($runner.ExitCode -eq 0) {
                Set-TaskBadge "success" "完成 · $secText"
                Append-Log ("[{0}] ✓ 「{1}」完成，退出码 0（耗时 {2}）。" -f $stamp, $script:currentTaskName, $secText)
                $cb = $script:onTaskCompleted
                $script:onTaskCompleted = $null
                if ($null -ne $cb) {
                    try { & $cb } catch { Append-Log ("[ERR] 后续操作失败：{0}" -f $_.Exception.Message) }
                }
            } else {
                Set-TaskBadge "error" "失败 ($($runner.ExitCode)) · $secText"
                Append-Log ("[{0}] ✕ 「{1}」执行失败，退出码 {2}（耗时 {3}）。" -f $stamp, $script:currentTaskName, $runner.ExitCode, $secText)
            }
            $script:onTaskCompleted = $null
            Refresh-AppProcessStatus
        }
    }
})

$statusTimer = New-Object System.Windows.Threading.DispatcherTimer
$statusTimer.Interval = [TimeSpan]::FromMilliseconds(1500)
$statusTimer.Add_Tick({
    Refresh-AppProcessStatus
})

# -----------------------------------------------------------------------------
# 控件事件绑定
# -----------------------------------------------------------------------------
$controls["RbConfigNative"].Add_Checked({ Update-DynamicLabels })
$controls["RbConfigDebug"].Add_Checked({ Update-DynamicLabels })
$controls["RbConfigRelease"].Add_Checked({ Update-DynamicLabels })
$controls["RbEditionFull"].Add_Checked({ Update-DynamicLabels })
$controls["RbEditionUniversal"].Add_Checked({ Update-DynamicLabels })
$controls["ChkNativeAot"].Add_Checked({ Update-DynamicLabels })
$controls["ChkNativeAot"].Add_Unchecked({ Update-DynamicLabels })
$controls["ChkSelfContained"].Add_Checked({ Update-DynamicLabels })
$controls["ChkSelfContained"].Add_Unchecked({ Update-DynamicLabels })

$controls["BtnBuildAndRun"].Add_Click({
    $mode = Get-SelectedBuildMode
    if ($controls["ChkAutoStop"].IsChecked) {
        $stopped = Stop-RepoAscliperProcesses { param($m) Append-Log ("[{0}] • {1}" -f (Get-Date).ToString("HH:mm:ss"), $m) }
        if ($stopped -gt 0) { Refresh-AppProcessStatus }
    }
    if ($mode -eq "Native") {
        Start-NativeBuildTask -includeCli $false -onSuccess ({ Launch-AscliperApp "Native" })
    } else {
        Start-BackgroundTask `
            -TaskName "编译并启动 ASCliper ($mode)" `
            -FileName "dotnet" `
            -Arguments "build `"$solutionPath`" -c $mode" `
            -DisplayCommand "dotnet build ASCliper.slnx -c $mode" `
            -OnSuccess ({ Launch-AscliperApp $mode }.GetNewClosure())
    }
})

$controls["BtnLaunchOnly"].Add_Click({
    $mode = Get-SelectedBuildMode
    $appExe = if ($mode -eq "Native") {
        Join-Path $nativeRunDir "ASCliper.App.exe"
    } else {
        Join-Path $repoRoot ("src\ASCliper.App\bin\{0}\net10.0\ASCliper.App.exe" -f $mode)
    }

    if (Test-Path $appExe) {
        [void](Launch-AscliperApp $mode)
    } else {
        $modeLabel = if ($mode -eq "Native") { "Native AOT" } else { $mode }
        Append-Log ("[{0}] • 未找到 {1} 构建产物，自动为您执行编译并启动..." -f (Get-Date).ToString("HH:mm:ss"), $modeLabel)
        if ($controls["ChkAutoStop"].IsChecked) {
            [void](Stop-RepoAscliperProcesses { param($m) Append-Log ("[{0}] • {1}" -f (Get-Date).ToString("HH:mm:ss"), $m) })
        }
        if ($mode -eq "Native") {
            Start-NativeBuildTask -includeCli $false -onSuccess ({ Launch-AscliperApp "Native" })
        } else {
            Start-BackgroundTask `
                -TaskName "编译并启动 ASCliper ($mode)" `
                -FileName "dotnet" `
                -Arguments "build `"$solutionPath`" -c $mode" `
                -DisplayCommand "dotnet build ASCliper.slnx -c $mode" `
                -OnSuccess ({ Launch-AscliperApp $mode }.GetNewClosure())
        }
    }
})

$controls["BtnBuildOnly"].Add_Click({
    $mode = Get-SelectedBuildMode
    if ($controls["ChkAutoStop"].IsChecked) {
        $stopped = Stop-RepoAscliperProcesses { param($m) Append-Log ("[{0}] • {1}" -f (Get-Date).ToString("HH:mm:ss"), $m) }
        if ($stopped -gt 0) { Refresh-AppProcessStatus }
    }
    if ($mode -eq "Native") {
        Start-NativeBuildTask -includeCli $true -onSuccess $null
    } else {
        Start-BackgroundTask `
            -TaskName "编译全方案 ($mode)" `
            -FileName "dotnet" `
            -Arguments "build `"$solutionPath`" -c $mode" `
            -DisplayCommand "dotnet build ASCliper.slnx -c $mode"
    }
})

$controls["BtnRunTests"].Add_Click({
    $mode = Get-SelectedBuildMode
    $cfg = if ($mode -eq "Debug") { "Debug" } else { "Release" }
    Start-BackgroundTask `
        -TaskName "运行单元测试 ($cfg)" `
        -FileName "dotnet" `
        -Arguments "test `"$solutionPath`" -c $cfg" `
        -DisplayCommand "dotnet test ASCliper.slnx -c $cfg"
})

$controls["BtnCleanBuild"].Add_Click({
    $mode = Get-SelectedBuildMode
    $cfg = if ($mode -eq "Debug") { "Debug" } else { "Release" }
    if ($controls["ChkAutoStop"].IsChecked) {
        $stopped = Stop-RepoAscliperProcesses { param($m) Append-Log ("[{0}] • {1}" -f (Get-Date).ToString("HH:mm:ss"), $m) }
        if ($stopped -gt 0) { Refresh-AppProcessStatus }
    }
    if ($mode -eq "Native" -and (Test-Path $nativeRunDir)) {
        try {
            $buildDir = Get-Item -LiteralPath $nativeRunDir -ErrorAction Stop
            if ($buildDir.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "原生输出目录是链接，已跳过清理。" }
            Get-ChildItem -LiteralPath $buildDir.FullName -Force -ErrorAction Stop |
                Where-Object { $_.Name -notin @("models", "data", "output") -and -not ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) } |
                ForEach-Object { Remove-Item -LiteralPath $_.FullName -Recurse -Force -ErrorAction Stop }
            Append-Log ("[{0}] • 已清理原生构建产物并保留模型及用户数据：{1}" -f (Get-Date).ToString("HH:mm:ss"), $nativeRunDir)
        } catch {
            Append-Log ("[ERR] 清理原生输出目录失败：{0}" -f $_.Exception.Message)
        }
    }
    Start-BackgroundTask `
        -TaskName "清理构建缓存 ($cfg)" `
        -FileName "dotnet" `
        -Arguments "clean `"$solutionPath`" -c $cfg" `
        -DisplayCommand "dotnet clean ASCliper.slnx -c $cfg"
})

$controls["BtnPackagePortable"].Add_Click({
    if (-not (Test-Path $publishScriptPath)) {
        Append-Log "[ERR] 未找到打包脚本：$publishScriptPath"
        return
    }

    $edition = Get-SelectedEdition
    $nativeAot = [bool]$controls["ChkNativeAot"].IsChecked
    $selfContained = [bool]$controls["ChkSelfContained"].IsChecked
    $createZip = [bool]$controls["ChkCreateZip"].IsChecked
    $skipCli = [bool]$controls["ChkSkipCli"].IsChecked
    $ffmpegPath = $controls["TxtFfmpegPath"].Text.Trim()
    $cudaDir = $controls["TxtCudaDir"].Text.Trim()

    if (-not [string]::IsNullOrWhiteSpace($ffmpegPath) -and -not (Test-Path $ffmpegPath)) {
        Append-Log "[ERR] 指定的 FFmpeg 路径不存在：$ffmpegPath"
        return
    }
    if ($edition -eq "Full" -and -not [string]::IsNullOrWhiteSpace($cudaDir) -and -not (Test-Path $cudaDir)) {
        Append-Log "[ERR] 指定的 CUDA 运行库目录不存在：$cudaDir"
        return
    }

    $psCallParts = @(
        "& '$(Escape-PsSingleQuoted $publishScriptPath)'",
        "-Edition '$edition'",
        "-Configuration 'Release'"
    )
    $displayParts = @(".\scripts\Publish-Portable.ps1", "-Edition $edition", "-Configuration Release")

    if ($nativeAot) {
        $psCallParts += "-NativeAot"
        $displayParts += "-NativeAot"
    } elseif ($selfContained) {
        $psCallParts += "-SelfContained"
        $displayParts += "-SelfContained"
    }
    if ($createZip) { $psCallParts += "-CreateZip"; $displayParts += "-CreateZip" }
    if ($skipCli) { $psCallParts += "-SkipCli"; $displayParts += "-SkipCli" }
    if (-not [string]::IsNullOrWhiteSpace($ffmpegPath)) {
        $psCallParts += "-FfmpegPath '$(Escape-PsSingleQuoted $ffmpegPath)'"
        $displayParts += "-FfmpegPath `"$ffmpegPath`""
    }
    if ($edition -eq "Full" -and -not [string]::IsNullOrWhiteSpace($cudaDir)) {
        $psCallParts += "-CudaLibsDirs @('$(Escape-PsSingleQuoted $cudaDir)')"
        $displayParts += "-CudaLibsDirs `"$cudaDir`""
    }

    $invokeExpr = $psCallParts -join " "
    $wrappedCommand = "[Console]::OutputEncoding = [System.Text.Encoding]::UTF8; `$OutputEncoding = [System.Text.Encoding]::UTF8; try { $invokeExpr; exit 0 } catch { [Console]::Error.WriteLine(`$_.Exception.Message); exit 1 }"
    $encodedCommand = [Convert]::ToBase64String([System.Text.Encoding]::Unicode.GetBytes($wrappedCommand))

    $pkgLabel = if ($nativeAot) { "Native AOT" } else { "Release JIT" }
    Start-BackgroundTask `
        -TaskName "打包便携版 ($edition · $pkgLabel)" `
        -FileName "powershell.exe" `
        -Arguments "-NoProfile -ExecutionPolicy Bypass -EncodedCommand $encodedCommand" `
        -DisplayCommand ($displayParts -join " ")
})

$controls["BtnAutoFfmpeg"].Add_Click({
    $found = Find-DefaultFfmpeg
    if (-not [string]::IsNullOrWhiteSpace($found)) {
        $controls["TxtFfmpegPath"].Text = $found
        Append-Log ("[{0}] ✓ 已检测到 FFmpeg：{1}" -f (Get-Date).ToString("HH:mm:ss"), $found)
    } else {
        Append-Log ("[{0}] • 未在项目目录或 PATH 中检测到 ffmpeg.exe，可手动浏览选择或留空。" -f (Get-Date).ToString("HH:mm:ss"))
    }
})

$controls["BtnBrowseFfmpeg"].Add_Click({
    $dlg = New-Object Microsoft.Win32.OpenFileDialog
    $dlg.Title = "选择 ffmpeg.exe（同目录 Shared DLL 会自动一并打包）"
    $dlg.Filter = "FFmpeg 可执行文件 (ffmpeg.exe)|ffmpeg.exe|所有文件 (*.*)|*.*"
    if (-not [string]::IsNullOrWhiteSpace($controls["TxtFfmpegPath"].Text) -and (Test-Path $controls["TxtFfmpegPath"].Text)) {
        $item = Get-Item $controls["TxtFfmpegPath"].Text
        $dlg.InitialDirectory = if ($item.PSIsContainer) { $item.FullName } else { $item.DirectoryName }
    } else {
        $dlg.InitialDirectory = $repoRoot
    }
    if ($dlg.ShowDialog($window)) {
        $controls["TxtFfmpegPath"].Text = $dlg.FileName
    }
})

$controls["BtnClearFfmpeg"].Add_Click({
    $controls["TxtFfmpegPath"].Text = ""
})

$controls["TxtFfmpegPath"].Add_TextChanged({
    $v = $controls["TxtFfmpegPath"].Text.Trim()
    $controls["TxtFfmpegPath"].ToolTip = if ([string]::IsNullOrWhiteSpace($v)) { "可填写 ffmpeg.exe 文件或目录路径，留空则不内置" } else { $v }
})

$controls["TxtCudaDir"].Add_TextChanged({
    $v = $controls["TxtCudaDir"].Text.Trim()
    $controls["TxtCudaDir"].ToolTip = if ([string]::IsNullOrWhiteSpace($v)) { "可选：包含 cublas64_12.dll / cudnn64_9.dll 等侧载运行库的目录" } else { $v }
})

$controls["BtnBrowseCuda"].Add_Click({
    $dlg = New-Object System.Windows.Forms.FolderBrowserDialog
    $dlg.Description = "选择包含 CUDA 12 / cuDNN 9 DLL 的目录"
    $dlg.ShowNewFolderButton = $false
    if (-not [string]::IsNullOrWhiteSpace($controls["TxtCudaDir"].Text) -and (Test-Path $controls["TxtCudaDir"].Text)) {
        $dlg.SelectedPath = $controls["TxtCudaDir"].Text
    }
    if ($dlg.ShowDialog() -eq [System.Windows.Forms.DialogResult]::OK) {
        $controls["TxtCudaDir"].Text = $dlg.SelectedPath
    }
    $dlg.Dispose()
})

$controls["BtnClearCuda"].Add_Click({
    $controls["TxtCudaDir"].Text = ""
})

function Invoke-CliUtility([string]$cliCommand, [string]$title) {
    $mode = Get-SelectedBuildMode
    $nativeCliExe = Join-Path $nativeRunDir "ASCliper.Cli.exe"
    if ($mode -eq "Native" -and (Test-Path $nativeCliExe)) {
        Start-BackgroundTask `
            -TaskName $title `
            -FileName $nativeCliExe `
            -Arguments $cliCommand `
            -DisplayCommand "dist\ASCliper-native-run\ASCliper.Cli.exe $cliCommand (Native AOT)"
        return
    }

    $cfg = if ($mode -eq "Debug") { "Debug" } else { "Release" }
    $cliExe = Join-Path $repoRoot ("src\ASCliper.Cli\bin\{0}\net10.0\ASCliper.Cli.exe" -f $cfg)
    if (Test-Path $cliExe) {
        Start-BackgroundTask `
            -TaskName $title `
            -FileName $cliExe `
            -Arguments $cliCommand `
            -DisplayCommand "ASCliper.Cli.exe $cliCommand ($cfg)"
    } else {
        $cliProj = Join-Path $repoRoot "src\ASCliper.Cli\ASCliper.Cli.csproj"
        Start-BackgroundTask `
            -TaskName $title `
            -FileName "dotnet" `
            -Arguments "run --project `"$cliProj`" -c $cfg -- $cliCommand" `
            -DisplayCommand "dotnet run --project src\ASCliper.Cli -c $cfg -- $cliCommand"
    }
}

$controls["BtnDoctor"].Add_Click({
    Invoke-CliUtility -cliCommand "doctor" -title "环境体检 (Doctor)"
})

$controls["BtnListModels"].Add_Click({
    Invoke-CliUtility -cliCommand "models" -title "模型状态 (Models)"
})

$controls["BtnKillApp"].Add_Click({
    $count = Stop-RepoAscliperProcesses { param($m) Append-Log ("[{0}] • {1}" -f (Get-Date).ToString("HH:mm:ss"), $m) }
    if ($count -eq 0) {
        Append-Log ("[{0}] • 当前没有正在运行的本仓库 ASCliper 进程。" -f (Get-Date).ToString("HH:mm:ss"))
    }
    Refresh-AppProcessStatus
})

$controls["BtnStopTask"].Add_Click({
    if ($script:isTaskActive) {
        Append-Log ("[{0}] ■ 正在终止当前任务进程树..." -f (Get-Date).ToString("HH:mm:ss"))
        $runner.Cancel()
    }
})

$controls["BtnCopyLog"].Add_Click({
    try {
        [System.Windows.Clipboard]::SetText($controls["TxtLog"].Text)
        $controls["BtnCopyLog"].Content = "已复制"
        $resetTimer = New-Object System.Windows.Threading.DispatcherTimer
        $resetTimer.Interval = [TimeSpan]::FromMilliseconds(1400)
        $resetTimer.Add_Tick({
            $controls["BtnCopyLog"].Content = "复制日志"
            $this.Stop()
        })
        $resetTimer.Start()
    } catch { }
})

$controls["BtnClearLog"].Add_Click({
    [void]$script:logBuffer.Clear()
    $controls["TxtLog"].Text = ""
    if (-not $script:isTaskActive) {
        Set-TaskBadge "idle" "空闲"
        $controls["TxtCommandPreview"].Text = "等待操作..."
    }
})

$controls["BtnOpenRepo"].Add_Click({ [void](Open-FolderInExplorer $repoRoot $false) })
$controls["BtnOpenDistTop"].Add_Click({ [void](Open-FolderInExplorer $distRoot $true) })
$controls["BtnOpenDistCard"].Add_Click({ [void](Open-FolderInExplorer $distRoot $true) })
$controls["BtnOpenModels"].Add_Click({ [void](Open-FolderInExplorer $modelsRoot $true) })
$controls["BtnOpenOutput"].Add_Click({ [void](Open-FolderInExplorer $outputRoot $true) })

$window.Add_Closing({
    $pollTimer.Stop()
    $statusTimer.Stop()
    if ($script:isTaskActive) {
        $runner.Cancel()
    }
})

# -----------------------------------------------------------------------------
# 启动初始化
# -----------------------------------------------------------------------------
$sdkVersion = Get-DotnetSdkVersion
$controls["TxtSdkBadge"].Text = ".NET SDK $sdkVersion"
$controls["TxtRepoPath"].Text = $repoRoot
$controls["TxtRepoPath"].ToolTip = $repoRoot

$autoFfmpeg = Find-DefaultFfmpeg
if (-not [string]::IsNullOrWhiteSpace($autoFfmpeg)) {
    $controls["TxtFfmpegPath"].Text = $autoFfmpeg
}

Update-DynamicLabels
Refresh-AppProcessStatus

Append-Log ("ASCliper 管理台已就绪 · .NET SDK {0}" -f $sdkVersion)
Append-Log ("仓库目录：{0}" -f $repoRoot)
if (-not [string]::IsNullOrWhiteSpace($autoFfmpeg)) {
    Append-Log ("已自动检测到 FFmpeg：{0}" -f $autoFfmpeg)
} else {
    Append-Log "未检测到本地 FFmpeg（打包便携版时可留空，或点击「浏览」指定 ffmpeg.exe）。"
}
Append-Log "提示：点击左侧「编译并启动」可自动处理旧进程占用，构建完成后直接拉起 ASCliper.App。"

# 离屏预览截图模式（仅用于界面布局验证）
if (-not [string]::IsNullOrWhiteSpace($RenderPreviewPath)) {
    $window.WindowStartupLocation = [System.Windows.WindowStartupLocation]::Manual
    $window.Left = -24000
    $window.Top = -24000
    $window.ShowInTaskbar = $false
    $window.ShowActivated = $false

    $window.Add_ContentRendered({
        $window.UpdateLayout()
        $target = [System.Windows.Media.Visual]$window.Content
        $w = [int][Math]::Ceiling($window.Content.ActualWidth)
        $h = [int][Math]::Ceiling($window.Content.ActualHeight)
        if ($w -le 0) { $w = 1144 }
        if ($h -le 0) { $h = 720 }

        $rtb = New-Object System.Windows.Media.Imaging.RenderTargetBitmap($w, $h, 96, 96, [System.Windows.Media.PixelFormats]::Pbgra32)
        $rtb.Render($target)

        $dir = Split-Path -Path $RenderPreviewPath -Parent
        if (-not [string]::IsNullOrWhiteSpace($dir) -and -not (Test-Path $dir)) {
            New-Item -ItemType Directory -Path $dir -Force | Out-Null
        }

        $encoder = New-Object System.Windows.Media.Imaging.PngBitmapEncoder
        $encoder.Frames.Add([System.Windows.Media.Imaging.BitmapFrame]::Create($rtb))
        $fs = [System.IO.File]::Open($RenderPreviewPath, [System.IO.FileMode]::Create)
        try {
            $encoder.Save($fs)
        } finally {
            $fs.Dispose()
        }
        $window.Close()
    })

    [void]$window.ShowDialog()
    exit 0
}

$pollTimer.Start()
$statusTimer.Start()
[void]$window.ShowDialog()
