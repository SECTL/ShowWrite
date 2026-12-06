using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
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
        private readonly Queue<double> _frameMs = new(180);
        private readonly Queue<double> _latencyMs = new(180);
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
            window.RequestAnimationFrame(overlay.OnFrame);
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
            instance._lastInputTicks = now;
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
        /// 检测渲染后端。TryGetFeature&lt;IPlatformGraphics&gt; 返回 null 表示没有可用的 GPU 设备，
        /// 此时 Avalonia 会退化到 CPU 光栅化——这是拖拽卡顿最可能的根因。
        /// </summary>
        private static string DetectBackend(TopLevel topLevel)
        {
            try
            {
                var feature = Application.Current?.TryGetFeature<IPlatformGraphics>();
                if (feature == null) return "软件渲染(CPU)";
                return feature.GetType().Name.Replace("PlatformGraphics", "").Replace("Platform", "");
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
            _lastInputTicks = 0;
            _running = true;
            _maxMs = 16.7;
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

            if (_lastFrameTicks >= 0)
            {
                double ms = (now - _lastFrameTicks) * 1000.0 / Stopwatch.Frequency;
                // 丢弃 120ms 以上的间隔：空闲时两次被动采样之间隔 ~250ms，那不是真实帧间隔
                if (ms is > 0 and < 120)
                {
                    _frameMs.Enqueue(ms);
                    while (_frameMs.Count > 180) _frameMs.Dequeue();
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
                    _latencyMs.Enqueue(latency);
                    while (_latencyMs.Count > 180) _latencyMs.Dequeue();
                }
            }

            // 最近 800ms 内有过输入：继续观察每一帧（真实拖拽帧率）
            if ((Stopwatch.GetTimestamp() - _lastInputTicks) * 1000.0 / Stopwatch.Frequency < 800)
            {
                EnsureFrameObserver();
            }
        }

        private bool _frameObserverPending;
        private long _lastInputTicks;

        /// <summary>同一时刻最多一个待处理帧回调，避免重复排队。</summary>
        private void EnsureFrameObserver()
        {
            if (!_running || _frameObserverPending) return;
            _frameObserverPending = true;
            _topLevel.RequestAnimationFrame(OnFrame);
        }

        /// <summary>
        /// 空闲时的被动采样：每 250ms 申请一帧来维持帧间隔基线，
        /// 不会形成自我驱动的无限渲染循环。
        /// </summary>
        private void RequestSample()
        {
            EnsureFrameObserver();
        }

        private void Update()
        {
            if (!_running) return;

            // 采样一帧用于测量帧间隔。同一时刻最多一个待处理请求，
            // 因此这里不会形成自我驱动的无限渲染循环。
            RequestSample();

            double nowMs = _clock.Elapsed.TotalMilliseconds;
            double elapsed = nowMs - _windowStartMs;

            // 用帧间隔反算 FPS，而不是数窗口内的帧数：
            // RequestAnimationFrame 在没有绘制需求时不会回调，数帧会得到 0；
            // 而帧间隔只在真正出帧时记录，反算出来的帧率才反映实际出帧能力。
            if (_frameMs.Count > 0)
            {
                var sorted = _frameMs.OrderBy(x => x).ToArray();
                _avgMs = sorted.Average();
                _p95Ms = sorted[Math.Min(sorted.Length - 1, (int)(sorted.Length * 0.95))];
                _maxMs = sorted[sorted.Length - 1];
                _fps = _avgMs > 0.01 ? 1000.0 / _avgMs : 0;
            }

            if (elapsed >= 500)
            {
                _cameraFps = _cameraFramesInWindow * 1000.0 / elapsed;
                _cameraFramesInWindow = 0;
                _windowStartMs = nowMs;
            }

            if (_latencyMs.Count > 0)
            {
                var sorted = _latencyMs.OrderBy(x => x).ToArray();
                _inputLatencyMs = sorted.Average();
                _inputLatencyP95 = sorted[Math.Min(sorted.Length - 1, (int)(sorted.Length * 0.95))];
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

            _text.Text =
                $"UI FPS {_fps,5:F1}(拖拽中)  帧 {_avgMs,5:F1}ms  p95 {_p95Ms,5:F1}ms  峰值 {_maxMs,5:F1}ms\n" +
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

        /// <summary>
        /// 同时把指标写进日志文件（%TEMP%\showwrite-perf.log），便于不看屏幕也能拿到数据。
        /// 每 1 秒最多写一行，避免日志本身影响性能。
        /// </summary>
        private void WriteLog(string line)
        {
            double nowMs = _clock.Elapsed.TotalMilliseconds;
            if (nowMs - _lastLogMs < 1000) return;
            _lastLogMs = nowMs;

            try
            {
                var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "showwrite-perf.log");
                System.IO.File.AppendAllText(path, $"{DateTime.Now:HH:mm:ss.fff} {line}{Environment.NewLine}");
            }
            catch
            {
                // 日志失败不能影响主流程
            }
        }
    }
}
