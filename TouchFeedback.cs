using System;
using System.Runtime.InteropServices;
using Avalonia.Controls;

namespace ShowWrite
{
    /// <summary>
    /// 关闭主窗口上的 Windows 触控/笔系统反馈（触点圈、点按、长按、双指右击等）。
    /// 只关闭系统反馈，不关闭 Avalonia 自己的触控输入处理。
    /// </summary>
    internal static class TouchFeedback
    {
        // FEEDBACK_TYPE: 1..11
        // 1 TOUCH_CONTACTVISUALIZATION, 2 PEN_BARRELVISUALIZATION, 3 PEN_TAP,
        // 4 PEN_DOUBLETAP, 5 PEN_PRESSANDHOLD, 6 PEN_RIGHTTAP,
        // 7 TOUCH_TAP, 8 TOUCH_DOUBLETAP, 9 TOUCH_PRESSANDHOLD,
        // 10 TOUCH_RIGHTTAP, 11 GESTURE_PRESSANDHOLD
        private const int FeedbackMin = 1;
        private const int FeedbackMax = 11;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowFeedbackSetting(
            IntPtr hwnd,
            int feedback,
            uint dwFlags,
            uint size,
            ref int configuration);

        public static void Disable(Window window)
        {
            try
            {
                var handle = window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
                if (handle == IntPtr.Zero) return;

                int disabled = 0;
                for (int feedback = FeedbackMin; feedback <= FeedbackMax; feedback++)
                {
                    SetWindowFeedbackSetting(handle, feedback, 0, sizeof(int), ref disabled);
                }
            }
            catch
            {
                // 系统不支持/调用失败不能影响主窗口交互
            }
        }
    }
}
