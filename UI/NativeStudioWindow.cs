using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Igtap.Tas.DesktopModel;
using Igtap.Tas.Core;
using N = Igtap.Tas.UI.NativeMethods;

namespace Igtap.Tas.UI
{
    // Own HWND and message loop, but the SAME process/Mono runtime as IGTAP.
    // This thread must never call Unity or mutate the session. All work goes
    // through StudioChannel and the existing main-thread command boundary.
    internal sealed class NativeStudioWindow : IStudioWindow
    {
        private readonly StudioChannel _channel;
        private readonly bool _visible;
        private Thread _thread;
        private IntPtr _handle;
        private volatile bool _close;
        private readonly N.WindowProc _procedure;
        private N.WindowSizeState _windowSize;
        private readonly Dictionary<int, IntPtr> _controls = new Dictionary<int, IntPtr>();
        private readonly List<Control> _layout = new List<Control>();
        private readonly Dictionary<int, bool> _availability = new Dictionary<int, bool>();
        private readonly Dictionary<int,string> _labels=new Dictionary<int,string>();
        private readonly HashSet<int> _readOnlyText=new HashSet<int>();
        private IntPtr _normalFont, _monoFont;
        private readonly NativeTheme _theme = new NativeTheme();
        private float _scale = 1;
        private int _tab;
        private Snapshot _shown;
        private string _name = "", _localError = "",_windowTitle="";
        private string[] _movies = Array.Empty<string>(), _states = Array.Empty<string>();
        private NativeFrameEditor _editor;
        private NativePathFinderWindow _pathFinder;
        private int _trajectorySequence, _trajectoryRefreshSequence;
        private bool _trajectoryRequested, _trajectoryEditDirty, _writingTrajectoryFrames;
        private int _trajectoryFrames = 280;
        internal IntPtr PathFinderHandle => _pathFinder?.Handle ?? IntPtr.Zero;
        internal IntPtr CheckpointMapHandle=>_pathFinder?.MapHandle??IntPtr.Zero;
        internal IntPtr EditorHandle => _editor?.Handle ?? IntPtr.Zero;
        private const uint Child = 0x50000000, TabStop = 0x10000;
        private const uint Back = NativeTheme.Back, Fore = NativeTheme.Text;
        private sealed class Control { public int Id, X, Y, Width, Height, Page; }
        private NativeTooltips _tooltips;
        internal IntPtr Handle => Interlocked.CompareExchange(ref _handle, IntPtr.Zero, IntPtr.Zero);
        internal bool ThreadAlive => _thread?.IsAlive == true;
        public NativeStudioWindow(StudioChannel channel, bool visible = true) { _channel = channel; _visible = visible; _procedure = Procedure; }
        public void Open()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) throw new PlatformNotSupportedException("The native studio window requires Windows.");
            if (ThreadAlive)
            {
                if (_close) throw new InvalidOperationException("The studio window is still closing. Open it again shortly.");
                if (Handle != IntPtr.Zero) N.PostMessage(Handle, 0x8001, IntPtr.Zero, IntPtr.Zero);
                return;
            }
            _close = false; _channel.Starting = true; _channel.Error = ""; _channel.Clear();
            _thread = new Thread(Run) { IsBackground = true, Name = "Tas Studio native window" };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
        }
        private void Run()
        {
            string className = "TasStudio.Native." + Guid.NewGuid().ToString("N");
            IntPtr instance = N.GetModuleHandle(null), dpi = IntPtr.Zero;
            bool registered = false;
            try
            {
                // Set DPI awareness only for this UI thread, never the game process.
                dpi = N.SetThreadDpiAwarenessContext(new IntPtr(-4));
                _theme.Scale(1);
                var wc = new N.WindowClass { Size = (uint)Marshal.SizeOf<N.WindowClass>(), Style = N.RedrawOnResize,
                    Procedure = Marshal.GetFunctionPointerForDelegate(_procedure), Instance = instance,
                    Cursor = N.LoadCursor(IntPtr.Zero, new IntPtr(32512)), Name = className };
                if (N.RegisterClassEx(ref wc) == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
                registered = true;
                IntPtr hwnd = N.CreateWindowEx(0, className, "Tas Studio - Controls", 0x02CF0000,
                    _visible ? unchecked((int)0x80000000) : -30000, _visible ? unchecked((int)0x80000000) : -30000,
                    980, 850, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
                if (hwnd == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
                NativeTheme.DarkTitle(hwnd);
                _theme.WindowIcon(hwnd);
                Interlocked.Exchange(ref _handle, hwnd);
                _scale = Math.Max(1, N.GetDpiForWindow(hwnd) / 96f);
                Build(); Fonts(); Layout();
                _editor = new NativeFrameEditor(_channel, hwnd, _visible);
                _pathFinder = new NativePathFinderWindow(_channel, hwnd, _visible);
                if (_close) { N.DestroyWindow(hwnd); return; }
                _channel.IsOpen = true; _channel.Starting = false;
                N.SetTimer(hwnd, new UIntPtr(1), 100, IntPtr.Zero);
                if (_visible) N.ShowWindow(hwnd, 5);
                int result;
                while ((result = N.GetMessage(out var message, IntPtr.Zero, 0, 0)) > 0)
                {
                    if (_editor != null && _editor.ProcessKey(ref message)) continue;
                    if (_pathFinder != null && _pathFinder.ProcessKey(ref message)) continue;
                    // Local shortcuts only. Ignore repeats, editor chords and text entry.
                    if (message.Id == 0x100 || message.Id == 0x104)
                    {
                        var classNameBuffer = new StringBuilder(64);
                        N.GetClassName(message.Hwnd, classNameBuffer, classNameBuffer.Capacity);
                        var bindings = _channel.Latest?.Bindings ?? new Keybinds();
                        int shortcut = bindings.MatchVirtualKey((int)message.WParam.ToUInt64(),
                            N.GetKeyState(16) < 0 || N.GetKeyState(17) < 0 || N.GetKeyState(18) < 0 || N.GetKeyState(0x5b) < 0 || N.GetKeyState(0x5c) < 0,
                            classNameBuffer.ToString().Equals("Edit", StringComparison.OrdinalIgnoreCase), (message.LParam.ToInt64() & (1L << 30)) != 0);
                        try
                        {
                            if (shortcut == (int)TasShortcut.Pause) Click(100);
                            else if (shortcut == (int)TasShortcut.Step) Click(101);
                            else if (shortcut == (int)TasShortcut.Stop) Click(102);
                            else if (shortcut == (int)TasShortcut.StepPu) Click(117);
                            else if (shortcut >= 0) { _tab = shortcut == (int)TasShortcut.Savestates ? 3 : 0; Layout(); _editor?.Open(); N.ShowWindow(hwnd, 5); N.SetForegroundWindow(hwnd); }
                        }
                        catch (Exception e) { _localError = e.Message; }
                        if (shortcut >= 0) continue;
                    }
                    var searchHandle = _pathFinder?.Handle ?? IntPtr.Zero;
                    var mapHandle = _pathFinder?.MapHandle ?? IntPtr.Zero;
                    var dialog = mapHandle!=IntPtr.Zero&&(message.Hwnd==mapHandle||N.IsChild(mapHandle,message.Hwnd))?mapHandle:
                        searchHandle != IntPtr.Zero && (message.Hwnd == searchHandle || N.IsChild(searchHandle, message.Hwnd)) ? searchHandle : hwnd;
                    if (!N.IsDialogMessage(dialog, ref message))
                    { N.TranslateMessage(ref message); N.DispatchMessage(ref message); }
                }
                if (result < 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            catch (Exception e) { _channel.Error = "Native window: " + e.Message; }
            finally
            {
                _tooltips?.Dispose(); _tooltips = null;
                _pathFinder?.Dispose(); _pathFinder = null;
                _editor?.Dispose(); _editor = null;
                var hwnd = Handle;
                if (hwnd != IntPtr.Zero) N.DestroyWindow(hwnd);
                Interlocked.Exchange(ref _handle, IntPtr.Zero);
                _channel.IsOpen = _channel.Starting = false; _channel.Clear();
                _controls.Clear(); _layout.Clear(); _availability.Clear(); _labels.Clear();_readOnlyText.Clear(); _shown = null; _name = _localError = _windowTitle = "";
                _movies = _states = Array.Empty<string>();
                _trajectorySequence = _trajectoryRefreshSequence = 0; _trajectoryEditDirty = false;
                _theme.Dispose();
                if (registered) N.UnregisterClass(className, instance);
                _normalFont = _monoFont = IntPtr.Zero;
                if (dpi != IntPtr.Zero) N.SetThreadDpiAwarenessContext(dpi);
            }
        }
        private IntPtr Procedure(IntPtr hwnd, uint message, IntPtr wp, IntPtr lp)
        {
            try
            {
                switch (message)
                {
                    case 0x10: _close = true; _channel.IsOpen = false; N.DestroyWindow(hwnd); return IntPtr.Zero; // WM_CLOSE
                    case 0x2: _tooltips?.Dispose(); _tooltips = null; N.KillTimer(hwnd, new UIntPtr(1)); Interlocked.Exchange(ref _handle, IntPtr.Zero); N.PostQuitMessage(0); return IntPtr.Zero;
                    case 0x5: if (_windowSize.ClientSizeChanged(lp)) Layout(); return IntPtr.Zero;
                    case N.WindowPosChanging: return N.PrepareWindowPosition(hwnd, wp, lp);
                    case N.EnterSizeMove: _windowSize.BeginDrag(); return IntPtr.Zero;
                    case N.ExitSizeMove: _windowSize.EndDrag(hwnd); return IntPtr.Zero;
                    case 0x24:
                        var size = Marshal.PtrToStructure<N.MinMax>(lp);
                        size.MinTrack.X = (int)(820 * _scale); size.MinTrack.Y = (int)(680 * _scale);
                        Marshal.StructureToPtr(size, lp, false); return IntPtr.Zero;
                    case 0x2E0:
                        _scale = (wp.ToInt64() & 0xffff) / 96f;
                        var rect = Marshal.PtrToStructure<N.Rect>(lp);
                        Fonts();
                        N.SetWindowPos(hwnd, IntPtr.Zero, rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top,
                            N.NoZOrder | N.NoActivate | N.NoCopyBits);
                        Layout(); return IntPtr.Zero;
                    case 0x113: _tooltips?.Refresh(); Refresh(); _editor?.Refresh(); _pathFinder?.Refresh(); return IntPtr.Zero; // WM_TIMER
                    case 0x14: return new IntPtr(1); // WM_ERASEBKGND; PaintPanels clears the background.
                    case 0xF: PaintPanels(hwnd); return IntPtr.Zero;
                    case 0x2B:
                        var item = Marshal.PtrToStructure<N.DrawItem>(lp);
                        if (item.Type == 4) _theme.Button(item, item.Id == 100 || item.Id == 108 || item.Id == 403,
                            item.Id == 10 && _tab == 0 || item.Id == 11 && _tab == 3 || item.Id == 13 && _tab == 4 || item.Id == 14 && _tab == 2, item.Id == 102);
                        else if (item.Id == 1) _theme.Header(item, _shown, "TAS STUDIO");
                        else if (item.Id == 21) _theme.Stats(item, _shown);
                        else if (item.Id == 23)
                        {
                            var area = item.Rect; N.FillRect(item.Dc, ref area, _theme.Brush(NativeTheme.Panel));
                            _theme.Label(item.Dc, area, Text(23), NativeTheme.Muted, _normalFont,
                                area.Bottom - area.Top < 40 * _scale ? 0x8824u : 0x8810u);
                        }
                        else if (item.Id == 2)
                        {
                            var area = item.Rect; N.FillRect(item.Dc, ref area, _theme.Brush(Back));
                            _theme.Box(item.Dc, area, NativeTheme.Panel);
                            var stripe = area; stripe.Right = stripe.Left + (int)(4 * _scale);
                            stripe.Top += (int)(8 * _scale); stripe.Bottom -= (int)(8 * _scale);
                            _theme.Box(item.Dc, stripe, NativeTheme.Amber, 4);
                            area.Left += (int)(14 * _scale); area.Right -= (int)(14 * _scale);
                            area.Top += (int)(8 * _scale); area.Bottom -= (int)(8 * _scale);
                            _theme.Label(item.Dc, area, Text(2), NativeTheme.Muted, _normalFont, 0x8810);
                        }
                        return new IntPtr(1);
                    case 0x111:
                        int id = (int)(wp.ToInt64() & 0xffff), notification = (int)((wp.ToInt64() >> 16) & 0xffff);
                        if (id == 603 && notification == 0x300 && !_writingTrajectoryFrames) _trajectoryEditDirty = true;
                        if (notification == 0) Click(id);
                        return IntPtr.Zero;
                    case 0x133: case 0x134: case 0x135: case 0x138:
                        uint surface = message == 0x133 || message == 0x134 ? NativeTheme.Input : NativeTheme.Panel;
                        N.SetTextColor(wp, message == 0x138 ? NativeTheme.Muted : Fore); N.SetBkColor(wp, surface);
                        return _theme.Brush(surface);
                    case 0x8001: if (_visible) { N.ShowWindow(hwnd, 9); N.SetForegroundWindow(hwnd); } return IntPtr.Zero;
                }
            }
            catch (Exception e) { _localError = e.Message; }
            // Never let a managed exception escape the native callback.
            return N.DefWindowProc(hwnd, message, wp, lp);
        }
        private void Add(int id, string kind, string text, int x, int y, int w, int h, int page = -1, uint style = 0)
        {
            if (kind == "BUTTON" && (style & 15) == 0) style |= 11; // BS_OWNERDRAW; native keyboard/click behavior.
            if (kind == "STATIC" && (id == 1 || id == 2 || id == 21 || id == 23)) style |= 13;
            IntPtr child = N.CreateWindowEx(0, kind, text, Child | style, 0, 0, 1, 1, Handle, new IntPtr(id), N.GetModuleHandle(null), IntPtr.Zero);
            if (child == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            _controls.Add(id, child); _layout.Add(new Control { Id = id, X = x, Y = y, Width = w, Height = h, Page = page });
            if(kind=="STATIC" || kind=="BUTTON"){_readOnlyText.Add(id);_labels[id]=text??"";}
            if (kind == "EDIT") N.SendMessage(child, 0xC5, new IntPtr(60), IntPtr.Zero);
            if (kind == "BUTTON" && (style & 15) == 3) N.SetWindowTheme(child, "", "");
        }
        private void Label(int id, string text, int y, int page, int height = 24) => Add(id, "STATIC", text, 0, y, 320, height, page);
        private void Button(int id, string text, int y, int page) => Add(id, "BUTTON", text, 0, y, 320, 30, page, TabStop);
        private void Edit(int id, string text, int y, int page, int x = 0, int width = 320) => Add(id, "EDIT", text, x, y, width, 26, page, 0x00800080 | TabStop);
        private void Check(int id, string text, int y, int page) => Add(id, "BUTTON", text, 0, y, 320, 24, page, 3 | TabStop);
        private void Combo(int id, int y, int page) => Add(id, "COMBOBOX", "", 0, y, 320, 250, page, 0x00200003 | TabStop);
        private void Build()
        {
            Add(1, "STATIC", "TAS STUDIO / Opening native window...", 0, 0, 1, 1);
            Add(2, "STATIC", "", 0, 0, 1, 1);
            Add(10, "BUTTON", "Run", 0, 0, 1, 1, -1, TabStop);
            Add(11, "BUTTON", "Savestates", 0, 0, 1, 1, -1, TabStop);
            Add(13, "BUTTON", "Checks", 0, 0, 1, 1, -1, TabStop);
            Add(14, "BUTTON", "Trajectory", 0, 0, 1, 1, -1, TabStop);
            Add(20, "STATIC", "Player stats", 0, 0, 1, 1);
            Add(21, "STATIC", "Waiting for player...", 0, 0, 1, 1);
            Add(22, "STATIC", "", 0, 0, 1, 1);
            Add(23, "STATIC", "", 0, 0, 1, 1);
            Label(121, "Recording and playback", 0, 0);
            Add(100, "BUTTON", "Pause / Resume", 0, 28, 154, 32, 0, TabStop);
            Add(101, "BUTTON", "Step one frame", 166, 28, 154, 32, 0, TabStop);
            Add(117, "BUTTON", "Step physics (PU)", 0, 68, 154, 32, 0, TabStop);
            Add(102, "BUTTON", "Stop + reload", 166, 68, 154, 32, 0, TabStop);
            Label(103, "Game speed (0.1–1×)", 111, 0); Edit(104, "1", 135, 0, 0, 110);
            Add(105, "BUTTON", "Apply speed", 122, 135, 198, 28, 0, TabStop);
            Label(106, "TAS filename", 176, 0); Edit(107, "my-run", 202, 0, 0, 182);
            Add(108, "BUTTON", "Save TAS", 194, 200, 126, 30, 0, TabStop);
            Label(122, "Editing tools", 249, 0);
            Add(115, "BUTTON", "Frame Editor", 0, 278, 154, 32, 0, TabStop);
            Add(120, "BUTTON", "Path finder", 166, 278, 154, 32, 0, TabStop);
            Check(116, "Use frame-list inputs while recording", 321, 0);
            Label(114, "Create and load TAS files from the in-game Mods menu.", 367, 0, 53);
            Button(118, "Save performance profile", 0, 4);
            Button(119, "Verify replay", 50, 4);
            Label(500, "Verify a fully recorded TAS from the main menu. A mismatch pauses at the first differing frame.", 100, 4, 92);
            Label(501, "", 280, 4, 150);
            Label(400, "Savestates for a paused recording", 0, 3); Label(401, "State name", 38, 3); Edit(402, "checkpoint-1", 64, 3);
            Button(403, "Save current state", 104, 3); Combo(404, 156, 3); Button(405, "Load selected state", 196, 3);
            Label(406, "Loading replays to the saved frame and pauses recording there.", 244, 3, 62);
            Check(601, "Show in-game trajectory", 0, 2);
            Label(602, "Preview length (1-2000 TAS frames)", 42, 2);
            Edit(603, "280", 72, 2); Button(604, "Apply preview settings", 112, 2);
            Button(607, "Refresh snapshot (paused)", 152, 2);
            Label(605, "", 194, 2, 100);
            Label(606, "Cyan: predicted path\r\nWhite cross: next frame\r\nYellow: end of preview\r\nRed: death | Orange: unsupported contact", 302, 2, 105);
            _tooltips = new NativeTooltips(Handle, _controls,
                (10, "Control recording and playback, save the TAS, or open an editing tool."),
                (11, "Save named states during paused recording and return to them later."),
                (13, "Compare replay timing and save a performance profile."),
                (14, "Display the predicted path in the game and control how far ahead it runs."),
                (100, "Pause or resume the active recording or playback. Closing the controls window pauses an advancing run."),
                (101, "Advance one recorded input frame while paused. Depending on the TAS frame rate, it may contain a physics update."),
                (117, "Advance inputs until the next physics update. The game's physics run at 50 updates per second."),
                (102, "Stop the active TAS and restore the saved scene or return to the main menu."),
                (104, "Set recording or playback speed from 0.1 to 1. Use a dot or comma for decimals. The movie's recorded FPS stays the same."),
                (105, "Apply the speed in the field. 1 is normal speed. 0.5 is half speed."),
                (107, "Name for the saved TAS file, without the .tas.json extension."),
                (108, "Save the current recording to the Movies folder. Apply any staged frame edits in the Frame Editor first."),
                (115, "Open the editable input timeline. Click or drag button cells, or double-click X and Y to change the movement axes."),
                (116, "During recording, use the timeline's inputs for existing frames. Live inputs are used when you reach the end."),
                (120, "Search for inputs between a chosen start frame and a finish or checkpoint route."),
                (402, "Name that identifies the savestate within the current TAS."),
                (403, "Capture the current state from a paused recording under this name."),
                (404, "Choose an existing savestate belonging to this TAS."),
                (405, "Replay to the selected savestate and pause there so you can continue editing."),
                (118, "Save recent timing and update measurements in data/performance."),
                (119, "Compare continuous and frame-stepped replay against the recorded references. Reports are saved in data/movies."),
                (601, "Draw the path predicted when the current inputs stay held. Pause once to capture the world for the simulator."),
                (603, "How many TAS frames to predict ahead, from 1 to 2000. Longer previews take more calculation."),
                (604, "Apply the preview length to the trajectory display."),
                (607, "While paused, recapture the world and player state used for the trajectory."));
            _trajectoryEditDirty = false;
        }
        private void Fonts()
        {
            _theme.Scale(_scale); _tooltips?.Scale(_scale); _normalFont = _theme.Normal; _monoFont = _theme.Mono;
            foreach (var control in _controls) N.SendMessage(control.Value, 0x30, control.Key == 3 || control.Key == 4 || control.Key == 21 ? _monoFont : _normalFont, IntPtr.Zero);
        }
        private void Layout()
        {
            var hwnd = Handle;
            if (hwnd == IntPtr.Zero || _controls.Count == 0) return;
            N.GetClientRect(hwnd, out var r);
            if (r.Right <= 0 || r.Bottom <= 0) return;
            int width = (int)(r.Right / _scale), height = (int)(r.Bottom / _scale);
            var moves = new List<(IntPtr Window, int X, int Y, int Width, int Height, uint Visibility)>(_controls.Count);
            void Move(int id, int x, int y, int w, int h, uint visibility = 0) => moves.Add((_controls[id],
                (int)(x * _scale), (int)(y * _scale), Math.Max(1, (int)(w * _scale)), Math.Max(1, (int)(h * _scale)), visibility));

            int middle = (width - 96) * 44 / 100, mx = 32, rx = mx + middle + 48;
            bool compact = height < 740;
            Move(1, 16, 16, width - 32, 124); Move(2, 16, height - 68, width - 32, 52);
            var tabs = new[] { (10, 0, 18), (11, 18, 30), (14, 48, 29), (13, 77, 23) };
            foreach (var (id, x, span) in tabs) Move(id, mx + x * middle / 100, 170, span * middle / 100 - 4, 32);
            int tableHeight = Math.Max(242, Math.Min(320, height - 480));
            Move(20, rx, 170, width - rx - 32, 30); Move(21, rx, 218, width - rx - 32, tableHeight);
            Move(22, rx, 234 + tableHeight, width - rx - 32, compact ? 44 : 66);
            Move(23, rx, (compact ? 282 : 310) + tableHeight, width - rx - 32, Math.Max(22, height - tableHeight - 398));
            foreach (var c in _layout.Where(c => c.Page >= 0))
            {
                bool visible = c.Page == _tab && !(compact && (c.Id == 114 || c.Id == 606));
                uint visibility = visible ? 0x0040u : 0x0080u; // SWP_SHOWWINDOW / SWP_HIDEWINDOW
                if (c.Id == 501)
                    Move(c.Id, mx, 498, middle, Math.Max(32, height - 592), visibility);
                else
                    Move(c.Id, mx + c.X * middle / 320, 218 + c.Y, c.Width * middle / 320, c.Height, visibility);
            }
            N.PositionChildren(moves);
            if (_shown != null) Details(_shown);
            N.RepaintLayout(hwnd);
        }
        private void PaintPanels(IntPtr hwnd)
        {
            var dc = N.BeginPaint(hwnd, out var paint);
            try
            {
                N.GetClientRect(hwnd, out var r); N.FillRect(dc, ref r, _theme.Brush(Back));
                int width = (int)(r.Right / _scale), height = (int)(r.Bottom / _scale);
                int middle = (width - 96) * 44 / 100;
                _theme.Box(dc, PanelRect(16, 154, middle + 32, height - 238), NativeTheme.Panel, 14);
                _theme.Box(dc, PanelRect(middle + 64, 154, width - middle - 80, height - 238), NativeTheme.Panel, 14);
            }
            finally { N.EndPaint(hwnd, ref paint); }
        }
        private N.Rect PanelRect(int x, int y, int w, int h) => new N.Rect { Left = (int)(x * _scale), Top = (int)(y * _scale), Right = (int)((x + w) * _scale), Bottom = (int)((y + h) * _scale) };
        private string Text(int id) { var s = new StringBuilder(512); N.GetWindowText(_controls[id], s, s.Capacity); return s.ToString(); }
        private void Text(int id, string text)
        {
            text=text??"";
            if(_readOnlyText.Contains(id))
            {if(_labels.TryGetValue(id,out var old) && old==text)return;N.SetWindowText(_controls[id],text);_labels[id]=text;}
            else if(Text(id)!=text)N.SetWindowText(_controls[id],text);
        }
        private bool Checked(int id) => N.SendMessage(_controls[id], 0xF0, IntPtr.Zero, IntPtr.Zero).ToInt64() == 1;
        private void SetCheck(int id, bool check) => N.SendMessage(_controls[id], 0xF1, new IntPtr(check ? 1 : 0), IntPtr.Zero);
        private int Selection(int id) => (int)N.SendMessage(_controls[id], id == 4 ? 0x188u : 0x147u, IntPtr.Zero, IntPtr.Zero);
        private void Enable(int id, bool enabled)
        {if(_availability.TryGetValue(id,out bool old) && old==enabled)return;_availability[id]=enabled;N.EnableWindow(_controls[id],enabled);}
        private bool Send(Command c) { bool sent = _channel.Send(c); _localError = sent ? "" : "Window is closing or commands are full. Nothing was sent."; return sent; }
        private void Click(int id)
        {
            if (_availability.TryGetValue(id, out bool available) && !available) return;
            if (id == 10 || id == 11 || id == 13 || id == 14) { _tooltips?.Hide(); _tab = id == 10 ? 0 : id == 11 ? 3 : id == 14 ? 2 : 4; Layout(); return; }
            switch (id)
            {
                case 100: Send(new Command { Action = "pause" }); break;
                case 101: Send(new Command { Action = "step" }); break;
                case 117: Send(new Command { Action = "stepPu" }); break;
                case 102: Send(new Command { Action = "stop" }); break;
                case 105: Send(new Command { Action = "speed", Speed = Text(104) }); break;
                case 108: Send(new Command { Action = "save", Name = Text(107) }); break;
                case 115: _editor?.Open(); break;
                case 116: Send(new Command { Action = "timelineInput", Authored = Checked(116) }); break;
                case 118: Send(new Command { Action = "saveProfile" }); break;
                case 119: Send(new Command { Action = "verifyReplay" }); break;
                case 120: _pathFinder?.Open(); break;
                case 601: case 604:
                    int frames = _trajectorySequence > 0 ? _trajectoryFrames : _channel.Latest?.TrajectoryFrames ?? 280;
                    if (id == 604 && (!int.TryParse(Text(603), out frames) || frames < 1 || frames > 2000))
                        throw new ArgumentException("Preview length must be 1-2000 TAS frames.");
                    var preview = new Command { Action = "trajectory", Authored = Checked(601), Count = frames };
                    if (Send(preview))
                    { _trajectorySequence = preview.Sequence; _trajectoryRequested = preview.Authored; _trajectoryFrames = frames; if (id == 604) _trajectoryEditDirty = false; }
                    break;
                case 607:
                    var refresh = new Command { Action = "trajectoryRefresh" };
                    if (Send(refresh)) _trajectoryRefreshSequence = refresh.Sequence;
                    break;
                case 403: Send(new Command { Action = "saveState", Name = Text(402) }); break;
                case 405: Send(new Command { Action = "loadState", Name = Text(404) }); break;
            }
        }
        private void Refresh()
        {
            var s = _channel.Latest; if (s == null) return;
            string title="Tas Studio v"+s.ModVersion+" - "+s.LoadedMap;
            if(title!=_windowTitle){N.SetWindowText(Handle,title);_windowTitle=title;}
            bool relayout = _shown == null || _shown.Mode != s.Mode || _shown.MainMenu != s.MainMenu;
            _shown = s;
            Text(501, s.AuditResult);
            // The game can take longer than one UI timer tick to acknowledge
            // a click, especially during a world capture. Preserve the user's
            // latest intent until that command's sequence has been processed.
            if (_trajectorySequence > 0 && s.CompletedSequence >= _trajectorySequence) _trajectorySequence = 0;
            if (_trajectoryRefreshSequence > 0 && s.CompletedSequence >= _trajectoryRefreshSequence) _trajectoryRefreshSequence = 0;
            bool previewPending = _trajectorySequence > 0;
            SetCheck(601, previewPending ? _trajectoryRequested : s.TrajectoryEnabled);
            if (!_trajectoryEditDirty && N.GetFocus() != _controls[603])
            {
                _writingTrajectoryFrames = true;
                try { Text(603, (previewPending ? _trajectoryFrames : s.TrajectoryFrames).ToString(CultureInfo.InvariantCulture)); }
                finally { _writingTrajectoryFrames = false; }
            }
            Enable(607, s.Active && s.Paused && !previewPending && _trajectoryRefreshSequence == 0 && s.TrajectoryEnabled);
            Text(605, previewPending ? "Applying preview settings..." : _trajectoryRefreshSequence > 0 ? "Refreshing trajectory snapshot..." : s.TrajectoryStatus);
            Enable(119, s.MainMenu && !s.Active && !s.PendingEdits && !s.AuditRunning && s.Frames > 0);
            Enable(105, !s.AuditRunning);
            Text(100, s.Bindings.Label(TasShortcut.Pause) + (s.Paused ? "  Resume" : "  Pause"));
            Text(101, s.Bindings.Label(TasShortcut.Step) + "  Step frame");
            Text(117, s.Bindings.Label(TasShortcut.StepPu) + "  Step physics");
            Text(102, s.Bindings.Label(TasShortcut.Stop) + "  Stop + reload");
            Text(114, "Create and load TAS files from the in-game Mods menu. " + s.Bindings.Label(TasShortcut.Editors) + " reopens these windows.");
            if (_channel.RequestedPage >= 0)
            {
                _tab = _channel.RequestedPage == 3 ? 3 : 0;
                _channel.RequestedPage = -1; _editor?.Open(); relayout = true;
            }
            Text(1, "TAS STUDIO / " + s.Mode.ToUpperInvariant() + (s.Paused ? " [PAUSED]" : "") + "    " + s.Cursor + " / " + s.Frames + " frames | Rerecords " + s.Rerecords + "\r\n" +
                s.Speed.ToString("0.##", CultureInfo.InvariantCulture) + "x requested | Target " + s.Fps + " FPS | " +
                (s.HasPerformanceSample ? "Actual " + s.ActualFps.ToString("0.0", CultureInfo.InvariantCulture) + " FPS | Achieved " +
                    s.AchievedSpeed.ToString("0.00", CultureInfo.InvariantCulture) + "x" + (s.Paused ? " (last sample)" : "") : "Measuring actual FPS..."));
            Text(2, !string.IsNullOrEmpty(_localError) ? _localError : !string.IsNullOrEmpty(s.Error) ? s.Error :
                !string.IsNullOrEmpty(s.PerformanceError) ? "FPS report: " + s.PerformanceError : s.Status);
            SetCheck(116, s.TimelineInput);
            if (_name != s.Name && N.GetFocus() != _controls[107]) { Text(107, s.Name); _name = s.Name; }
            Enable(100, s.CanTransport); Enable(101, s.CanTransport); Enable(102, s.Active); Enable(108, s.Frames > 0);
            Enable(117, s.CanTransport);

            Enable(403, s.CanState); Enable(405, s.CanState);
            Text(108, s.Dirty ? "Save movie *" : "Save movie");
            List(404, s.States, ref _states);
            Text(21, "STAT          CURRENT        NEXT\r\n\r\n" + string.Join("\r\n", s.Stats.Select(r => r.Name.PadRight(12) + r.Current.PadLeft(9) + " " + r.Next.PadLeft(9))));
            Details(s);
            Text(23, s.Prediction);
            if (relayout) Layout();
        }
        private void Details(Snapshot s)
        {
            N.GetClientRect(Handle, out var area); bool compact = area.Bottom / _scale < 740;
            string wait = s.FramesUntilPu < 0 ? "--" : s.FramesUntilPu.ToString();
            Text(22, compact ? "Next PU in " + wait + " frames  |  PUs: " + s.Pus + "\r\nInput: " + s.InputSource :
                "Frames until next PU: " + wait + "\r\n1 = next frame | PUs: " + s.Pus + "\r\nPrediction: " + s.InputSource);
        }
        private void List(int id, string[] values, ref string[] previous)
        {
            if (previous.SequenceEqual(values)) return;
            string selected = Text(id); N.SendMessage(_controls[id], 0x14B, IntPtr.Zero, IntPtr.Zero);
            foreach (string value in values) N.SendText(_controls[id], 0x143, IntPtr.Zero, value);
            N.SendMessage(_controls[id], 0x14E, new IntPtr(Math.Max(0, Array.IndexOf(values, selected))), IntPtr.Zero); previous = values;
        }
        public void Dispose()
        {
            _close = true; _channel.IsOpen = false;
            if (Handle != IntPtr.Zero) N.PostMessage(Handle, 0x10, IntPtr.Zero, IntPtr.Zero);
            // Do not Join from Unity's main thread: Windows can send synchronous
            // activation messages there while this thread is destroying its HWND.
        }
    }
}
