using Avalonia;
using Avalonia.Logging;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace ShowWrite
{
    internal class Program
    {
        [DllImport("kernel32.dll")]
        private static extern bool AllocConsole();

        [DllImport("kernel32.dll")]
        private static extern bool FreeConsole();

        public static bool RandomNoteMode { get; private set; }

        /// <summary>UI 调试模式：显示 FPS/帧耗时等性能浮层（--uidebug 或 F12）。</summary>
        public static bool UiDebugMode { get; private set; }

        /// <summary>是否已分配控制台（--debug）：用于把 Avalonia 的渲染后端日志打出来。</summary>
        public static bool ConsoleMode { get; private set; }

        public static List<string> FilesToOpen { get; private set; } = new List<string>();

        private static readonly string[] SupportedImageExtensions = { ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".webp" };
        private static readonly string[] SupportedPdfExtensions = { ".pdf" };

        [STAThread]
        public static void Main(string[] args)
        {
            bool showConsole = false;

            foreach (var arg in args)
            {
                if (arg.Equals("--randomnote", StringComparison.OrdinalIgnoreCase) ||
                    arg.Equals("-rn", StringComparison.OrdinalIgnoreCase))
                {
                    RandomNoteMode = true;
                    continue;
                }

                if (arg.Equals("--debug", StringComparison.OrdinalIgnoreCase) ||
                    arg.Equals("-d", StringComparison.OrdinalIgnoreCase))
                {
                    showConsole = true;
                    continue;
                }

                if (arg.Equals("--uidebug", StringComparison.OrdinalIgnoreCase) ||
                    arg.Equals("-ud", StringComparison.OrdinalIgnoreCase))
                {
                    UiDebugMode = true;
                    continue;
                }

                var ext = Path.GetExtension(arg).ToLowerInvariant();
                if (IsSupportedExtension(ext) && File.Exists(arg))
                {
                    FilesToOpen.Add(Path.GetFullPath(arg));
                }
            }

            // 单实例：已有同模式实例时，把待打开文件转发过去并激活它的窗口，然后退出
            if (!SingleInstance.TryAcquire(RandomNoteMode, new List<string>(FilesToOpen)))
                return;

            // 控制台输出默认已关闭，仅在需要调试时通过参数启用
            if (showConsole)
            {
                AllocConsole();
                Console.Title = "ShowWrite - 控制台输出";
                ConsoleMode = true;
            }

            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }

        /// <summary>供已运行实例在启动阶段缓存转发过来的文件。</summary>
        public static void AddPendingFiles(IEnumerable<string> files)
        {
            lock (FilesToOpen)
            {
                foreach (var file in files)
                {
                    if (!string.IsNullOrEmpty(file) && !FilesToOpen.Contains(file))
                        FilesToOpen.Add(file);
                }
            }
        }

        /// <summary>取走待导入文件（主窗口创建后调用）。</summary>
        public static List<string> TakePendingFiles()
        {
            lock (FilesToOpen)
            {
                var files = new List<string>(FilesToOpen);
                FilesToOpen.Clear();
                return files;
            }
        }

        private static bool IsSupportedExtension(string ext)
        {
            foreach (var supported in SupportedImageExtensions)
                if (ext == supported) return true;
            foreach (var supported in SupportedPdfExtensions)
                if (ext == supported) return true;
            return false;
        }

        public static AppBuilder BuildAvaloniaApp()
        {
            // 渲染后端优先级：先把所有 GPU 路径都试一遍，全失败才退回 CPU 软件渲染。
            // Avalonia 默认只尝试 [AngleEgl, Software]，一旦 ANGLE(D3D11) 初始化失败就
            // 没有任何其它 GPU 兜底，会静默退化到 CPU 光栅化 —— 1920×1080 下每帧要 CPU
            // 重采样数百万像素，实测只有 ~3.8fps、拖拽严重滞后（画面落后指针 速度×帧间隔）。
            // 补齐 Vulkan / WGL(OpenGL) 两条 GPU 路径，大幅提高拿到硬件加速的概率。
            var options = new Win32PlatformOptions
            {
                RenderingMode = new[]
                {
                    Win32RenderingMode.AngleEgl,   // GPU：D3D11 via ANGLE（首选）
                    Win32RenderingMode.Vulkan,     // GPU：原生 Vulkan
                    Win32RenderingMode.Wgl,        // GPU：原生 OpenGL
                    Win32RenderingMode.Software,   // 兜底：保证极端环境仍能启动
                },

                // ANGLE(D3D11) 会枚举机器上的多个显示适配器。本机装有
                // "Todesk Virtual Display Adapter" 这类虚拟显示驱动，若被选中会导致
                // D3D11 设备创建失败并退化到软件渲染。这里强制优先选真实硬件 GPU
                // （Intel 核显），显式跳过虚拟适配器与软件光栅化器（WARP/Basic Render）。
                GraphicsAdapterSelectionCallback = adapters =>
                {
                    if (adapters == null || adapters.Count == 0)
                        return 0;

                    int fallback = -1;
                    for (int i = 0; i < adapters.Count; i++)
                    {
                        var name = adapters[i]?.Description ?? string.Empty;

                        if (name.Contains("Virtual") || name.Contains("Todesk") ||
                            name.Contains("Basic Render") || name.Contains("WARP"))
                            continue;

                        if (name.Contains("Intel"))
                            return i;

                        if (fallback < 0)
                            fallback = i;
                    }

                    return fallback >= 0 ? fallback : 0;
                },
            };

            var builder = AppBuilder.Configure<App>()
                .UsePlatformDetect()
                .With(options)
                .WithInterFont()
                // 默认只输出 Warning 及以上；--debug 时降到 Information，
                // 才能看到 Avalonia 到底选用了哪个渲染后端、哪些后端初始化失败。
                .LogToTrace(ConsoleMode ? LogEventLevel.Information : LogEventLevel.Warning);

            // --debug 时把 Avalonia 的渲染相关日志同时写到控制台和
            // %TEMP%\showwrite-avalonia.log，用于确认后端选择与回退原因。
            if (ConsoleMode)
            {
                Trace.Listeners.Add(new ConsoleTraceListener());
                try
                {
                    var logPath = Path.Combine(Path.GetTempPath(), "showwrite-avalonia.log");
                    if (File.Exists(logPath)) File.Delete(logPath);
                    Trace.Listeners.Add(new BackendLogListener(logPath));
                }
                catch
                {
                    // 日志文件创建失败不影响启动
                }
            }

            // 注意：这里绝对不能用 Verbose 级别把日志写文件。
            // Verbose 会记录每一次属性变更，而 UI 每帧有大量属性变更，
            // 同步写盘会把 UI 线程彻底堵死（表现为启动后卡死、摄像头连不上）。
            return builder;
        }

        /// <summary>
        /// 只把“渲染相关”的 Avalonia 日志行落盘，避免全量日志（尤其 Information 级别）
        /// 带来额外 I/O 与卡顿，干扰性能判断。
        /// </summary>
        private sealed class BackendLogListener : TraceListener
        {
            private readonly string _path;
            private readonly object _gate = new();

            private static readonly string[] Keywords =
            {
                "rendering", "render mode", "graphics", "angle", "vulkan",
                "wgl", "opengl", "adapter", "gpu", "software", "hardware"
            };

            public BackendLogListener(string path) => _path = path;

            public override void Write(string? message) => WriteLine(message);

            public override void WriteLine(string? message)
            {
                if (string.IsNullOrEmpty(message)) return;

                var lower = message.ToLowerInvariant();
                bool match = false;
                foreach (var kw in Keywords)
                {
                    if (lower.Contains(kw)) { match = true; break; }
                }
                if (!match) return;

                try
                {
                    lock (_gate)
                        File.AppendAllText(_path, $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}");
                }
                catch
                {
                    // 日志失败不能影响主流程
                }
            }
        }
    }
}
