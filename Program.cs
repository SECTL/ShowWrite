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
            // 渲染后端优先级：用户要求优先 WGL(OpenGL)，失败再退到 ANGLE，最后软件渲染。
            // Avalonia 12 的 ANGLE(EGL) 原生库是 av_libglesv2.dll（已随 Avalonia.Angle.Windows.Natives
            // 复制到输出目录，EGL 与 GLES 入口都在这个 dll 里）。
            // 注意：WGL 会忽略 CompositionMode 直接 SwapBuffers；只有 ANGLE 才使用下面的合成模式。
            // 注意：不要加 Vulkan！没有真实 Vulkan 驱动的机器上会初始化到软件实现（lavapipe），
            // "成功"但只有 ~10fps，比软件渲染还慢，且会抢先于 GPU 路径执行。
            // 可用环境变量 SHOWWRITE_RENDER_BACKEND=angle|wgl|software 强制指定，便于排查。
            var forcedBackend = Environment.GetEnvironmentVariable("SHOWWRITE_RENDER_BACKEND")?.Trim().ToLowerInvariant();
            Win32RenderingMode[] renderingModes = forcedBackend switch
            {
                "wgl" => new[]
                {
                    Win32RenderingMode.Wgl,
                    Win32RenderingMode.AngleEgl,
                    Win32RenderingMode.Software,
                },
                "angle" => new[]
                {
                    Win32RenderingMode.AngleEgl,
                    Win32RenderingMode.Wgl,
                    Win32RenderingMode.Software,
                },
                "software" => new[] { Win32RenderingMode.Software },
                _ => new[]
                {
                    // 用户确认 WGL 在目标机器上优先使用
                    Win32RenderingMode.Wgl,
                    // WGL 不可用时的 GPU 兜底
                    Win32RenderingMode.AngleEgl,
                    // 软件渲染：保证极端环境仍能启动
                    Win32RenderingMode.Software,
                },
            };

            var options = new Win32PlatformOptions
            {
                RenderingMode = renderingModes,

                // WGL 下每个顶层窗口都需要独立 OpenGL 上下文。Popup（更多菜单、画笔设置、
                // 清屏滑块等）默认会创建独立窗口，在部分老驱动上会创建失败导致“二级窗口打不开”。
                // 开启后 Popup 直接嵌入主窗口渲染，不再依赖额外的 OpenGL 顶层窗口。
                OverlayPopups = true,

                // CompositionMode 只在 ANGLE(D3D11) 下生效，WGL 会忽略它直接 SwapBuffers。
                // DirectComposition：DWM 合成路径保证 vsync；RedirectionSurface 作为最后兜底。
                // （WinUIComposition 也可用，但老驱动兼容性不如 DirectComposition。）
                CompositionMode = new[]
                {
                    Win32CompositionMode.DirectComposition,
                    Win32CompositionMode.RedirectionSurface,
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
