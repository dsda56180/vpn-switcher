using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace VPNSwitcher;

public enum HudAccent
{
    Blue,
    Orange
}

/// <summary>
/// 连接/断开过渡动画悬浮卡片（HUD）：不抢焦点、不显示在任务栏、点击穿透，自动淡入/淡出。
/// 与 macOS 版 TransitionHUDController 视觉与节奏保持一致。
/// </summary>
public static class TransitionHud
{
    public static Action<Action> UiInvoke { get; set; }

    private static readonly Color BlueAccent = Color.FromArgb(64, 156, 255);
    private static readonly Color OrangeAccent = Color.FromArgb(255, 159, 10);

    private static HudForm _form;

    public static void ShowProgress(string title, string subtitle, HudAccent kind)
    {
        Invoke(() => GetForm().BeginProgress(title, subtitle, kind == HudAccent.Blue ? BlueAccent : OrangeAccent));
    }

    public static void ShowResult(string title, string subtitle, bool ok)
    {
        Invoke(() => GetForm().ShowResultCard(title, subtitle, ok));
    }

    public static void HideNow()
    {
        Invoke(() => { if (_form != null && !_form.IsDisposed) _form.HideImmediate(); });
    }

    public static void Shutdown()
    {
        try
        {
            UiInvoke?.Invoke(() =>
            {
                try { _form?.Dispose(); } catch { }
                _form = null;
            });
        }
        catch { }
    }

    private static HudForm GetForm()
    {
        if (_form == null || _form.IsDisposed) _form = new HudForm();
        return _form;
    }

    private static void LogErr(string step, Exception ex)
    {
        try
        {
            System.IO.File.AppendAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "vpnswitcher_hud_error.log"),
                $"[{DateTime.Now:HH:mm:ss.fff}] {step}: {ex.GetType().FullName}: {ex.Message}\n{ex.StackTrace}\n\n");
        }
        catch { }
    }

    private static void Invoke(Action a)
    {
        try
        {
            if (UiInvoke != null) UiInvoke(() =>
            {
                try { a(); }
                catch (Exception ex) { LogErr("inner", ex); }
            });
            else a();
        }
        catch (Exception ex) { LogErr("outer", ex); }
    }

    private sealed class HudForm : Form
    {
        private const int WS_EX_NOACTIVATE = 0x08000000;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WM_NCHITTEST = 0x84;

        private enum Mode { Hidden, Progress, Result, FadeOut }

        private readonly System.Windows.Forms.Timer _timer;
        private readonly Stopwatch _sw = Stopwatch.StartNew();
        private Mode _mode = Mode.Hidden;
        private long _modeStartMs;
        private double _fadeFromOpacity = 1.0;
        private bool _resultFromHidden;

        private string _title = "";
        private string _subtitle = "";
        private Color _accent = Color.FromArgb(64, 156, 255);
        private bool _ok = true;
        private float _angle;

        private int _baseX, _baseY;
        private static readonly Font TitleFont = new Font("Microsoft YaHei UI", 11f, FontStyle.Bold);
        private static readonly Font SubFont = new Font("Microsoft YaHei UI", 9f, FontStyle.Regular);

        public HudForm()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            Width = 376;
            Height = 86;
            BackColor = Color.FromArgb(28, 32, 41);
            Opacity = 0;
            Region = new Region(CreateRoundPath(new Rectangle(0, 0, Width, Height), 18));

            _timer = new System.Windows.Forms.Timer { Interval = 16 };
            _timer.Tick += OnTick;
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW;
                return cp;
            }
        }

        protected override void WndProc(ref Message m)
        {
            // 鼠标点击穿透到下层窗口
            if (m.Msg == WM_NCHITTEST)
            {
                m.Result = new IntPtr(-1); // HTTRANSPARENT
                return;
            }
            base.WndProc(ref m);
        }

        private void ComputeBasePosition()
        {
            Rectangle area = Screen.FromPoint(Cursor.Position).WorkingArea;
            _baseX = area.Right - Width - 22;
            _baseY = area.Bottom - Height - 18;
        }

        public void BeginProgress(string title, string subtitle, Color accent)
        {
            ComputeBasePosition();
            _mode = Mode.Progress;
            _title = title;
            _subtitle = subtitle;
            _accent = accent;
            _angle = 0;
            _modeStartMs = _sw.ElapsedMilliseconds;

            if (!Visible)
            {
                Opacity = 0;
                Location = new Point(_baseX, _baseY + 14);
                Show();
            }
            else
            {
                Opacity = 1;
                Location = new Point(_baseX, _baseY);
            }
            _timer.Start();
            Invalidate();
        }

        public void ShowResultCard(string title, string subtitle, bool ok)
        {
            _resultFromHidden = !Visible;
            if (_resultFromHidden)
            {
                ComputeBasePosition();
                Location = new Point(_baseX, _baseY);
                Opacity = 0;
                Show();
            }
            _mode = Mode.Result;
            _title = title;
            _subtitle = subtitle;
            _ok = ok;
            _accent = ok ? Color.FromArgb(46, 204, 113) : Color.FromArgb(255, 159, 10);
            _modeStartMs = _sw.ElapsedMilliseconds;
            _timer.Start();
            Invalidate();
        }

        public void HideImmediate()
        {
            _timer.Stop();
            _mode = Mode.Hidden;
            try { Hide(); } catch { }
        }

        private void OnTick(object sender, EventArgs e)
        {
            float t = (float)(_sw.ElapsedMilliseconds - _modeStartMs) / 1000f;

            if (_mode == Mode.Progress)
            {
                float p = Math.Min(1f, t / 0.26f);
                float ease = 1f - (float)Math.Pow(1 - p, 3);
                Opacity = ease;
                int ny = _baseY + (int)Math.Round((1f - ease) * 14);
                if (Location.X != _baseX || Location.Y != ny) Location = new Point(_baseX, ny);
                _angle = (t * 380f) % 360f;
                Invalidate();
            }
            else if (_mode == Mode.Result)
            {
                if (_resultFromHidden)
                {
                    float ep = Math.Min(1f, t / 0.18f);
                    Opacity = ep;
                    int ny = _baseY + (int)Math.Round((1f - ep) * 10);
                    if (Location.Y != ny) Location = new Point(_baseX, ny);
                }
                if (t >= 2.2f)
                {
                    _mode = Mode.FadeOut;
                    _modeStartMs = _sw.ElapsedMilliseconds;
                    _fadeFromOpacity = Opacity;
                }
                Invalidate();
            }
            else if (_mode == Mode.FadeOut)
            {
                float p = Math.Min(1f, t / 0.4f);
                Opacity = Math.Max(0, _fadeFromOpacity * (1 - p));
                Invalidate();
                if (p >= 1f) HideImmediate();
            }
        }

        private static GraphicsPath CreateRoundPath(Rectangle rect, int radius)
        {
            int d = radius * 2;
            var path = new GraphicsPath();
            if (rect.Width <= d || rect.Height <= d)
            {
                path.AddRectangle(rect);
                path.CloseFigure();
                return path;
            }
            path.AddArc(rect.X, rect.Y, d, d, 180, 90);
            path.AddArc(rect.Right - d - 1, rect.Y, d, d, 270, 90);
            path.AddArc(rect.Right - d - 1, rect.Bottom - d - 1, d, d, 0, 90);
            path.AddArc(rect.X, rect.Bottom - d - 1, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        private static float EaseOutBack(float x)
        {
            const float c1 = 1.70158f;
            const float c3 = c1 + 1f;
            float xm = x - 1f;
            return 1f + c3 * xm * xm * xm + c1 * xm * xm;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            using (var bgPath = CreateRoundPath(new Rectangle(0, 0, Width, Height), 18))
            using (var bgBrush = new LinearGradientBrush(new Point(0, 0), new Point(Width, Height),
                       Color.FromArgb(36, 41, 53), Color.FromArgb(25, 28, 37)))
            using (var borderPen = new Pen(Color.FromArgb(55, 255, 255, 255), 1f))
            {
                g.FillPath(bgBrush, bgPath);
                g.DrawPath(borderPen, bgPath);
            }

            float cx = 46f, cy = Height / 2f;

            if (_mode == Mode.Progress)
            {
                using var track = new Pen(Color.FromArgb(38, 255, 255, 255), 4.2f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                g.DrawEllipse(track, cx - 18, cy - 18, 36, 36);

                using var arc = new Pen(_accent, 4.2f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                g.DrawArc(arc, cx - 18, cy - 18, 36, 36, _angle, 115f);

                // 中心小锁图标（线性绘制，清晰无字体兼容问题）
                using var shackle = new Pen(Color.FromArgb(235, 240, 250), 2.2f);
                g.DrawArc(shackle, cx - 5f, cy - 11f, 10f, 10f, 180, 180);
                using var lockBrush = new SolidBrush(Color.FromArgb(235, 240, 250));
                using (var bodyPath = CreateRoundPath(new Rectangle((int)(cx - 6.5f), (int)(cy - 4f), 13, 11), 3))
                    g.FillPath(lockBrush, bodyPath);
            }
            else
            {
                float t = (float)(_sw.ElapsedMilliseconds - _modeStartMs) / 1000f;
                float scale = t < 0.45f ? EaseOutBack(Math.Min(1f, t / 0.45f)) : 1f;
                if (scale < 0.05f) scale = 0.05f;

                var state = g.Save();
                g.TranslateTransform(cx, cy);
                g.ScaleTransform(scale, scale);
                using (var cBrush = new SolidBrush(_accent))
                    g.FillEllipse(cBrush, -18, -18, 36, 36);

                using var markPen = new Pen(Color.White, 3.2f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                if (_ok)
                {
                    g.DrawLines(markPen, new[]
                    {
                        new PointF(-8f, 0f),
                        new PointF(-2f, 6f),
                        new PointF(8f, -6f)
                    });
                }
                else
                {
                    g.DrawLine(markPen, 0, -9, 0, 3);
                    using var dotBrush = new SolidBrush(Color.White);
                    g.FillEllipse(dotBrush, -1.8f, 7f, 3.6f, 3.6f);
                }
                g.Restore(state);
            }

            var titleRect = new Rectangle(82, 20, Width - 100, 24);
            var subRect = new Rectangle(82, 49, Width - 100, 20);
            const TextFormatFlags flags = TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter;
            TextRenderer.DrawText(g, _title, TitleFont, titleRect, Color.FromArgb(245, 247, 252), flags);
            TextRenderer.DrawText(g, _subtitle, SubFont, subRect, Color.FromArgb(165, 174, 190), flags);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { _timer?.Stop(); _timer?.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
