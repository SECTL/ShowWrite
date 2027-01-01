using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;

namespace ShowWrite
{
    /// <summary>
    /// UI 调试浮层：--uidebug 启动即显示，F12 随时开关。
    ///
    /// 关键指标说明（按排查顺序）：
    ///   UI FPS     —— 合成器实际出帧率，直接决定“跟不跟手”；
    ///   帧间隔     —— 相邻两帧的时间差，p95/max 能看出卡顿尖峰；
    ///   输入→上屏  —— 从指针事件到下一帧提交的耗时，这才是用户感知的“拖拽延迟”；
    ///   UI 排队    —— Dispatcher 积压，大说明 UI 线程被占用；
    ///   后端       —— 是 GPU(ANGLE/D3D11) 还是软件渲染，弱机降级到软件会直接掉到个位数帧率。
    /// </summary>
    public sealed class UiDebugOverlay
    {
        private static UiDebugOverlay? s_instance;

        private readonly TopLevel _topLevel;
        private readonly Border _root;
        private readonly TextBlock _text;
        private readonly Queue<(double AtMs, double Ms)> _frameMs = new(240);
        private readonly Queue<(double AtMs, double Ms)> _latencyMs = new(240);
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly DispatcherTimer _timer;
        private readonly string _backend;

        private long _lastFrameTicks = -1;
        private long _pendingInputTicks;
        private int _framesInWindow;
        private int _cameraFramesInWindow;
        private double _windowStartMs;
        private double _fps;
        private double _cameraFps;
        private double _avgMs = 16.7;
        private double _p95Ms = 16.7;
        private double _maxMs = 16.7;
        private double _inputLatencyMs;
        private double _inputLatencyP95;
        private double _uiLagMs;
        private bool _running;

        public static bool IsAttached => s_instance != null;

        private UiDebugOverlay(TopLevel topLevel, string backend)
        {
            _topLevel = topLevel;
            _backend = backend;

            _text = new TextBlock
            {
                FontFamily = new FontFamily("Consolas, Microsoft YaHei"),
                FontSize = 12,
                Foreground = Brushes.White,
                Margin = new Thickness(10, 6),
                Text = "UI FPS --",
                LineHeight = 17,
            };

            _root = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(190, 0, 0, 0)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(120, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top,
                Margin = new Thickness(12),
                Padding = new Thickness(2),
                IsHitTestVisible = false,
                Child = _text,
                ZIndex = 900,
            };

            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            _timer.Tick += (_, _) => Update();

            if (topLevel is Window window)
            {
                window.Closed += (_, _) => Detach();
            }
        }

        /// <summary>在窗口内容根面板上挂载调试浮层。</summary>
        public static void Attach(Window window)
        {
            if (s_instance != null)
            {
                s_instance._root.IsVisible = true;
                s_instance.ResetCounters();
                return;
            }

            if (window.Content is not Panel panel)
            {
                return;
            }

            var overlay = new UiDebugOverlay(window, DetectBackend(window));
            panel.Children.Add(overlay._root);
            s_instance = overlay;

            overlay._running = true;
            overlay._windowStartMs = overlay._clock.Elapsed.TotalMilliseconds;
            // 不再在这里主动请求一帧：没有输入时调试浮层不应该驱动渲染循环。
            overlay._timer.Start();
        }

        /// <summary>F12 开关。</summary>
        public static void Toggle(Window window)
        {
            if (s_instance == null)
            {
                Attach(window);
                return;
            }

            s_instance._root.IsVisible = !s_instance._root.IsVisible;
            if (s_instance._root.IsVisible)
            {
                s_instance.ResetCounters();
            }
            else
            {
                s_instance.StopTicking();
            }

            // 强制提交一帧：F12 切换浮层后尽快把新画面交给合成器/DWM，
            // 避免截图工具或窗口缩略图拿到切换前的旧帧。
            s_instance._topLevel.InvalidateVisual();
            s_instance._topLevel.RequestAnimationFrame(_ => { });
        }

        /// <summary>
        /// 指针按下/移动时调用，用于统计“输入→上屏”延迟。
        /// 记录本批最早的时间戳，并请求一次帧回调：回调触发时（下一帧渲染前），
        /// “现在 - 最早输入时间”就是用户感受到的拖拽延迟，逐事件真值，无采样量化。
        /// </summary>
        public static void NotifyInput()
        {
            var instance = s_instance;
            if (instance == null || !instance._root.IsVisible) return;

            long now = Stopwatch.GetTimestamp();
            if (instance._pendingInputTicks == 0)
            {
                instance._pendingInputTicks = now;
            }
            instance.EnsureFrameObserver();
        }

        // ---- 分段耗时统计：定位每帧时间到底花在哪里 ----

        private static long s_segmentStart;
        private static string s_segmentName = "";

        private double _cameraCopyMs;
        private double _inkRenderMs;
        private int _inkRenderCount;
        private int _cameraCopyCount;

        /// <summary>开始统计一个耗时片段（仅 UI 调试开启时有效，正常运行时零开销）。</summary>
        public static void BeginSegment(string name)
        {
            if (s_instance == null || !s_instance._root.IsVisible) return;
            s_segmentName = name;
            s_segmentStart = Stopwatch.GetTimestamp();
        }

        /// <summary>结束当前耗时片段。</summary>
        public static void EndSegment()
        {
            var instance = s_instance;
            if (instance == null || !instance._root.IsVisible) return;
            if (s_segmentStart == 0) return;

            double ms = (Stopwatch.GetTimestamp() - s_segmentStart) * 1000.0 / Stopwatch.Frequency;
            s_segmentStart = 0;

            switch (s_segmentName)
            {
                case "camera":
                    instance._cameraCopyMs += ms;
                    instance._cameraCopyCount++;
                    break;
                case "ink":
                    instance._inkRenderMs += ms;
                    instance._inkRenderCount++;
                    break;
            }
        }

        /// <summary>摄像头每拉取一帧调用一次（在 UI 线程）。</summary>
        public static void CountCameraFrame()
        {
            var instance = s_instance;
            if (instance == null || !instance._root.IsVisible) return;
            instance._cameraFramesInWindow++;
        }

        /// <summary>
        /// 检测渲染后端。
        /// 注意：不能用 Application.TryGetFeature&lt;IPlatformGraphics&gt;()。Avalonia 12 的
        /// Application.TryGetFeature 只支持 IPlatformSettings / IActivatableLifetime，
        /// 其他类型一律返回 null，导致这里永远误报「软件渲染(CPU)」。
        /// Win32GlManager 初始化成功后会把实际选中的 IPlatformGraphics 注册到 AvaloniaLocator。
        /// </summary>
        private static string DetectBackend(TopLevel topLevel)
        {
            try
            {
                // Avalonia 12.1 的引用程序集把 AvaloniaLocator.Current 隐藏了（运行时仍是 public），
                // 因此这里用反射读取实际注册的 IPlatformGraphics，避免再次被编译期 API 限制误导。
                var resolver = typeof(AvaloniaLocator)
                    .GetProperty("Current", BindingFlags.Public | BindingFlags.Static)?
                    .GetValue(null);
                var graphics = resolver
                    ?.GetType()
                    .GetMethod("GetService", BindingFlags.Public | BindingFlags.Instance, null,
                        new[] { typeof(Type) }, null)
                    ?.Invoke(resolver, new object[] { typeof(IPlatformGraphics) }) as IPlatformGraphics;

                if (graphics == null) return "软件渲染(CPU)";

                return graphics.GetType().Name switch
                {
                    "D3D11AngleWin32PlatformGraphics" => "ANGLE(D3D11)",
                    "D3D9AngleWin32PlatformGraphics" => "ANGLE(D3D9)",
                    "WglPlatformOpenGlInterface" => "WGL(OpenGL)",
                    "VulkanPlatformGraphics" => "Vulkan",
                    _ => graphics.GetType().Name,
                };
            }
            catch
            {
                return "探测失败";
            }
        }

        private void ResetCounters()
        {
            _frameMs.Clear();
            _latencyMs.Clear();
            _framesInWindow = 0;
            _cameraFramesInWindow = 0;
            _windowStartMs = _clock.Elapsed.TotalMilliseconds;
            _lastFrameTicks = -1;
            _pendingInputTicks = 0;
            _running = true;
            _maxMs = 0;
            _timer.Start();
        }

        private void StopTicking()
        {
            _running = false;
            _timer.Stop();
        }

        private void Detach()
        {
            StopTicking();
            s_instance = null;
        }

        /// <summary>
        /// 帧回调。两个来源：输入驱动的连续观察（拖拽期间每帧都测），以及
        /// 定时器每 250ms 的被动采样（空闲时避免自我驱动的渲染循环）。
        /// 拖拽期间画面本来就在持续失效重绘，这里的连续请求只是“随帧观察”，
        /// 不会额外增加渲染负担。
        /// </summary>
        private void OnFrame(TimeSpan timestamp)
        {
            _frameObserverPending = false;
            if (!_running) return;

            long now = _clock.ElapsedTicks;
            double nowMs = now * 1000.0 / Stopwatch.Frequency;

            if (_lastFrameTicks >= 0)
            {
                double ms = (now - _lastFrameTicks) * 1000.0 / Stopwatch.Frequency;
                // 丢弃 120ms 以上的间隔：空闲时两次采样之间隔很久，那不是真实帧间隔
                if (ms is > 0 and < 120)
                {
                    _frameMs.Enqueue((nowMs, ms));
                    while (_frameMs.Count > 240) _frameMs.Dequeue();
                }
            }
            _lastFrameTicks = now;
            _framesInWindow++;

            // 输入→上屏：本批最早一次指针事件，到这一帧（渲染前回调）的间隔。
            // 注意两边必须用同一时间基准：NotifyInput 存的是 Stopwatch.GetTimestamp()
            // （机器绝对计数），这里也要用 GetTimestamp，不能用 _clock.ElapsedTicks（秒表相对刻度）。
            long pending = _pendingInputTicks;
            if (pending != 0)
            {
                _pendingInputTicks = 0;
                double latency = (Stopwatch.GetTimestamp() - pending) * 1000.0 / Stopwatch.Frequency;
                if (latency is >= 0 and < 3000)
                {
                    _latencyMs.Enqueue((nowMs, latency));
                    while (_latencyMs.Count > 240) _latencyMs.Dequeue();
                }
            }

            // 不在这里自动续订下一帧：由新的输入事件（NotifyInput）再请求。
            // 否则鼠标一旦动过，浮层会自我驱动渲染循环，测到的帧率失去参考意义。
        }

        private bool _frameObserverPending;

        /// <summary>同一时刻最多一个待处理帧回调，避免重复排队。</summary>
        private void EnsureFrameObserver()
        {
            if (!_running || _frameObserverPending) return;
            _frameObserverPending = true;
            _topLevel.RequestAnimationFrame(OnFrame);
        }

        /// <summary>丢弃时间窗口外的旧样本，避免“启动时很快、之后越来越慢”的陈旧平均值误导。</summary>
        private static void PurgeOldSamples(Queue<(double AtMs, double Ms)> queue, double nowMs, double windowMs)
        {
            while (queue.Count > 0 && nowMs - queue.Peek().AtMs > windowMs)
            {
                queue.Dequeue();
            }
        }

        private void Update()
        {
            if (!_running) return;

            double nowMs = _clock.Elapsed.TotalMilliseconds;
            double elapsed = nowMs - _windowStartMs;

            // 只统计最近 1.5 秒内的真实帧间隔：交互停止后旧样本自动过期，
            // 不会像之前的 180 个样本累积队列那样长期显示过时的“平均帧率”。
            PurgeOldSamples(_frameMs, nowMs, 1500);
            PurgeOldSamples(_latencyMs, nowMs, 2000);

            if (_frameMs.Count > 0)
            {
                var sorted = _frameMs.Select(x => x.Ms).OrderBy(x => x).ToArray();
                _avgMs = sorted.Average();
                _p95Ms = sorted[Math.Min(sorted.Length - 1, (int)(sorted.Length * 0.95))];
                _maxMs = sorted[sorted.Length - 1];
                _fps = _avgMs > 0.01 ? 1000.0 / _avgMs : 0;
            }
            else
            {
                _fps = 0;
                _avgMs = 0;
                _p95Ms = 0;
                _maxMs = 0;
            }

            if (elapsed >= 500)
            {
                _cameraFps = _cameraFramesInWindow * 1000.0 / elapsed;
                _cameraFramesInWindow = 0;
                _windowStartMs = nowMs;
            }

            if (_latencyMs.Count > 0)
            {
                var sorted = _latencyMs.Select(x => x.Ms).OrderBy(x => x).ToArray();
                _inputLatencyMs = sorted.Average();
                _inputLatencyP95 = sorted[Math.Min(sorted.Length - 1, (int)(sorted.Length * 0.95))];
            }
            else
            {
                _inputLatencyMs = 0;
                _inputLatencyP95 = 0;
            }

            var postWatch = Stopwatch.StartNew();
            Dispatcher.UIThread.Post(() => _uiLagMs = postWatch.Elapsed.TotalMilliseconds, DispatcherPriority.Background);

            double cameraAvg = _cameraCopyCount > 0 ? _cameraCopyMs / _cameraCopyCount : 0;
            double inkAvg = _inkRenderCount > 0 ? _inkRenderMs / _inkRenderCount : 0;

            var line =
                $"UI FPS {_fps,5:F1}  帧 {_avgMs,5:F1}ms  p95 {_p95Ms,5:F1}ms  峰值 {_maxMs,5:F1}ms  " +
                $"输入→上屏 {_inputLatencyMs,5:F1}ms (p95 {_inputLatencyP95,5:F1})  " +
                $"UI排队 {_uiLagMs,4:F1}ms  " +
                $"相机拷贝 {cameraAvg,5:F2}ms×{_cameraCopyCount}  笔迹层 {inkAvg,5:F2}ms×{_inkRenderCount}  " +
                $"后端 {_backend}  相机 {_cameraFps,3:F0}fps";

            string state = _frameMs.Count > 0 ? "(交互中)" : "(空闲)";
            _text.Text =
                $"UI FPS {_fps,5:F1}{state}  帧 {_avgMs,5:F1}ms  p95 {_p95Ms,5:F1}ms  峰值 {_maxMs,5:F1}ms\n" +
                $"输入→上屏 {_inputLatencyMs,5:F1}ms (p95 {_inputLatencyP95,5:F1})  UI排队 {_uiLagMs,4:F1}ms\n" +
                $"相机拷贝 {cameraAvg,5:F2}ms×{_cameraCopyCount}   笔迹层 {inkAvg,5:F2}ms×{_inkRenderCount}\n" +
                $"后端 {_backend}  相机 {_cameraFps,3:F0}fps";

            _cameraCopyMs = 0;
            _cameraCopyCount = 0;
            _inkRenderMs = 0;
            _inkRenderCount = 0;

            WriteLog(line);
        }

        private double _lastLogMs;
        private readonly object _logWriteLock = new();

        /// <summary>
        /// 同时把指标写进日志文件（%TEMP%\showwrite-perf.log），便于不看屏幕也能拿到数据。
        /// 每 1 秒最多写一行，并且放到线程池写，避免磁盘 I/O 卡住 UI/渲染线程。
        /// </summary>
        private void WriteLog(string line)
        {
            double nowMs = _clock.Elapsed.TotalMilliseconds;
            if (nowMs - _lastLogMs < 1000) return;
            _lastLogMs = nowMs;

            var text = $"{DateTime.Now:HH:mm:ss.fff} {line}{Environment.NewLine}";
            System.Threading.ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "showwrite-perf.log");
                    lock (_logWriteLock)
                    {
                        System.IO.File.AppendAllText(path, text);
                    }
                }
                catch
                {
                    // 日志失败不能影响主流程
                }
            });
        }
    }
}
