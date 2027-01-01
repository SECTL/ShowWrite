using System;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Threading;

namespace ShowWrite
{
    /// <summary>
    /// WGL 窗口在最小化/打开新窗口的 DWM 过渡动画中，DWM 可能截到未呈现的 OpenGL 表面而闪黑。
    /// 这里做两件事：
    /// 1. 对应用窗口关闭 DWM 过渡动画，让窗口直接完成最小化/显示；
    /// 2. 新窗口先用 DWMWA_CLOAK 隐藏，至少渲染出两帧后再显示，避免出现全黑的初始帧。
    /// </summary>
    internal static class WindowTransitions
    {
        private const int DwmwaTransitionsForcedisabled = 3;
        private const int DwmwaCloak = 13;

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        public static void Disable(Window window)
        {
            try
            {
                // 构造阶段若底层 HWND 已存在就立即设置；否则等窗口创建后再补一次。
                ApplyTransitionsDisabled(window);
                window.Opened += (_, _) => ApplyTransitionsDisabled(window);
            }
            catch
            {
                // 关闭动画失败不能影响窗口正常显示
            }
        }

        /// <summary>在窗口真正显示前先 cloaking，等待两帧渲染完成后再取消 cloak。</summary>
        public static void HideUntilFirstFrame(Window window)
        {
            try
            {
                if (!SetCloaked(window, true))
                    return;

                bool revealed = false;

                void Reveal()
                {
                    if (revealed) return;
                    revealed = true;
                    SetCloaked(window, false);
                }

                // 兜底：即使 RequestAnimationFrame 没有回调，也最多隐藏 300ms。
                var fallback = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
                fallback.Tick += (_, _) =>
                {
                    fallback.Stop();
                    Reveal();
                };
                fallback.Start();
                window.Closed += (_, _) => fallback.Stop();

                // 连续等两帧：第一帧把内容渲染出来，第二帧回调时取消 cloak。
                int frames = 0;
                void WaitFrame(TimeSpan _)
                {
                    if (revealed) return;
                    frames++;
                    if (frames >= 2)
                        Reveal();
                    else
                        window.RequestAnimationFrame(WaitFrame);
                }

                window.Opened += (_, _) =>
                {
                    window.RequestAnimationFrame(WaitFrame);
                    // 防止 StartRendering 之前没有任何帧需求
                    window.InvalidateVisual();
                };
            }
            catch
            {
                SetCloaked(window, false);
            }
        }

        /// <summary>设置/取消 DWMWA_CLOAK。返回是否成功。</summary>
        public static bool SetCloaked(Window window, bool cloaked)
        {
            try
            {
                var handle = window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
                if (handle == IntPtr.Zero) return false;

                int value = cloaked ? 1 : 0;
                return DwmSetWindowAttribute(handle, DwmwaCloak, ref value, sizeof(int)) == 0;
            }
            catch
            {
                return false;
            }
        }

        private static void ApplyTransitionsDisabled(Window window)
        {
            try
            {
                var handle = window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
                if (handle == IntPtr.Zero) return;

                int disabled = 1;
                DwmSetWindowAttribute(handle, DwmwaTransitionsForcedisabled, ref disabled, sizeof(int));
            }
            catch
            {
            }
        }
    }
}
