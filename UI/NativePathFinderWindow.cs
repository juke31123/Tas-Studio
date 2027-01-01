using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Igtap.Tas.Core.Search;
using Igtap.Tas.DesktopModel;
using N = Igtap.Tas.UI.NativeMethods;

namespace Igtap.Tas.UI
{
    // Third top-level window on Studio's existing STA thread. Unity is reached
    // only by queued commands; the search itself runs in the external worker.
    internal sealed class NativePathFinderWindow : IDisposable
    {
        private readonly StudioChannel _channel;
        private readonly IntPtr _owner;
        private readonly bool _visible;
        private readonly N.WindowProc _procedure;
        private N.WindowSizeState _windowSize;
        private readonly NativeTheme _theme = new NativeTheme();
        private readonly Dictionary<int, IntPtr> _controls = new Dictionary<int, IntPtr>();
        private readonly Dictionary<int, string> _text = new Dictionary<int, string>();
        private IntPtr _handle;
        private string _className, _localError = "",_windowTitle="";
        private float _scale = 1;
        private bool _initialised, _followCursor;
        private bool? _manualFrameFields;
        private int _followedFrame;
        private int _scroll, _page;
        private NativeCheckpointMap _map;
        private NativeTooltips _tooltips;
        private SearchRoutePreview[] _listedRoutes;
        private static readonly int[][] Pages = {
            new[] { 1, 2, 3, 4, 5, 6, 7, 8, 15, 16, 17, 18, 32, 33, 35, 50, 53, 86 },
            new[] { 9, 10, 13, 14, 20, 21, 22, 23, 24, 25, 34, 40, 51, 52, 54, 55, 57, 58, 59, 60, 61, 62, 63, 64, 65, 73, 77, 81, 82, 83, 84, 85 },
            new[] { 30, 45, 74, 75, 76, 78, 79, 80 }
        };
        internal const string CrossingHelp = "Improve Run tries to cut loops where the selected path crosses itself. Time comes first. Necessary crossings are allowed. Change this between passes.";
        private static readonly (int Id, SearchUpgrades Upgrade, string Label)[] UpgradeControls = {
            (58, SearchUpgrades.OmniDash, "Omni dash"),
            (59, SearchUpgrades.BlockSwap, "Block swap"),
            (60, SearchUpgrades.RefillOrbs, "Refill orbs"),
            (61, SearchUpgrades.Zippers, "Zippers")
        };
        internal IntPtr Handle => _handle;
        internal IntPtr MapHandle=>_map?.Handle??IntPtr.Zero;
        public bool ProcessKey(ref N.Message message)=>_map?.ProcessKey(ref message)==true;
        public NativePathFinderWindow(StudioChannel channel, IntPtr owner, bool visible)
        { _channel = channel; _owner = owner; _visible = visible; _procedure = Procedure; }
        public void Open()
        {
            if (_handle != IntPtr.Zero) { if (_visible) { N.ShowWindow(_handle, 9); N.SetForegroundWindow(_handle); } return; }
            _windowTitle="";
            if (_className == null)
            {
                _className = "TasStudio.PathFinder." + Guid.NewGuid().ToString("N");
                var wc = new N.WindowClass { Size = (uint)Marshal.SizeOf<N.WindowClass>(), Style = N.RedrawOnResize, Instance = N.GetModuleHandle(null),
                    Procedure = Marshal.GetFunctionPointerForDelegate(_procedure), Cursor = N.LoadCursor(IntPtr.Zero, new IntPtr(32512)),
                    Background = _theme.Brush(NativeTheme.Back), Name = _className };
                if (N.RegisterClassEx(ref wc) == 0) { _className = null; throw new Win32Exception(Marshal.GetLastWin32Error()); }
            }
            _handle = N.CreateWindowEx(0, _className, "Tas Studio - Path finder", 0x02EF0000,
                _visible ? unchecked((int)0x80000000) : -30000, _visible ? unchecked((int)0x80000000) : -30000,
                920, 740, _owner, IntPtr.Zero, N.GetModuleHandle(null), IntPtr.Zero);
            if (_handle == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            NativeTheme.DarkTitle(_handle); _theme.WindowIcon(_handle);
            _scale = Math.Max(1, N.GetDpiForWindow(_handle) / 96f); _theme.Scale(_scale);
            Add(70, "BUTTON", "Search setup"); Add(71, "BUTTON", "Advanced options"); Add(72, "BUTTON", "Results");
            Add(1, "STATIC", "Route"); Add(16, "STATIC", "Search limits"); Add(17, "STATIC", "Algorithm");
            Add(18, "STATIC", "Use Advanced options for movement, checkpoint scoring, and worker settings.");
            Add(73, "STATIC", "Checkpoint scoring"); Add(40, "STATIC", "Solver resources");
            Add(2, "STATIC", "Start frame"); Add(3, "EDIT", "0"); Add(4, "BUTTON", "Use current TAS frame");
            Add(5, "STATIC", "Maximum frames"); Add(6, "EDIT", "180");
            Add(86, "BUTTON", "Automatic frame target", true);
            Add(7, "STATIC", "Search time (seconds)"); Add(8, "EDIT", "30");
            Add(9, "STATIC", "CPU workers"); Add(10, "EDIT", "2");
            Add(13, "STATIC", "Input hold hint"); Add(14, "EDIT", "1");
            Add(15,"STATIC","Place a finish point on the checkpoint map.");
            Add(20, "STATIC", "Allowed abilities");
            Add(21, "BUTTON", "Jump", true); Add(22, "BUTTON", "Extra air jump", true);
            Add(23, "BUTTON", "Dash", true); Add(24, "BUTTON", "Wall jump", true);
            foreach (var control in UpgradeControls) Add(control.Id, "BUTTON", control.Label, true);
            Add(62, "STATIC", "");
            Add(63, "BUTTON", "Try wallclips", true);
            Add(84, "BUTTON", "Try Pauslifts", true);
            N.SendMessage(_controls[84], 0xF1, IntPtr.Zero, IntPtr.Zero);
            N.EnableWindow(_controls[84], false);
            Add(85, "BUTTON", "Maintain momentum", true);
            Add(77, "BUTTON", "Extra time for wallclips", true);
            N.EnableWindow(_controls[77], false);
            Add(64, "STATIC", "Routes kept per point");
            Add(65, "EDIT", "1");
            N.SendMessage(_controls[63], 0xF1, IntPtr.Zero, IntPtr.Zero);
            Add(25, "STATIC", "Enable any abilities the solver may use if the player unlocks them.");
            Add(26, "BUTTON", "Start search"); Add(27, "BUTTON", "Cancel / discard preview");
            Add(28, "BUTTON", "Verify in game"); Add(29, "BUTTON", "Use verified route");
            Add(30, "EDIT", ""); Add(31, "STATIC", ""); Add(66, "STATIC", "Ready to search");
            Add(32, "COMBOBOX", "");
            Add(74, "COMBOBOX", ""); Add(75, "BUTTON", "Improve Run");
            Add(76, "BUTTON", "Replay selected route");
            Add(78, "STATIC", "Improve (s)"); Add(79, "EDIT", "30");
            Add(80, "BUTTON", "Avoid crossings", true);
            N.SendMessage(_controls[80], 0xF1, IntPtr.Zero, IntPtr.Zero);
            N.EnableWindow(_controls[75], false);
            N.EnableWindow(_controls[76], false);
            foreach(var mode in new[] {"Beam search", "Exhaustive input chain", "Wave search"}) N.SendText(_controls[32],0x143,IntPtr.Zero,mode);
            N.SendMessage(_controls[32],0x14E,IntPtr.Zero,IntPtr.Zero);
            Add(33, "EDIT", "R:1-30; R+J:1-6; R:1-40");
            Add(34, "BUTTON", "Work stealing (experimental)",true);
            Add(35, "BUTTON", "Checkpoint map...");
            Add(50,"BUTTON","Allow extra frames",true);Add(51,"STATIC","Extra frames allowed");Add(52,"EDIT","1000");
            Add(53,"BUTTON","Time per checkpoint",true);Add(54,"BUTTON","Score with lookahead",true);Add(55,"EDIT","60");
            Add(57, "BUTTON", "GPU Assist (Beam)", true);
            Add(81, "BUTTON", "GPU Search (experimental)", true);
            Add(82, "BUTTON", "Batch: 16,384");
            Add(83, "STATIC", "");
            N.EnableWindow(_controls[81], false);
            N.EnableWindow(_controls[82], false);
            N.SendMessage(_controls[57], 0xF1, IntPtr.Zero, IntPtr.Zero);
            N.EnableWindow(_controls[57], false);
            N.SendMessage(_controls[33], 0xC5, new IntPtr(4000), IntPtr.Zero);
            Add(45, "STATIC", "Verify in game, then use Save edits in the Frame Editor.");
            _tooltips = new NativeTooltips(_handle, _controls,
                (70, "Pick a TAS start frame, mark the route, and set the search limits."),
                (71, "Control permitted movement, checkpoint scoring, and CPU or GPU resources."),
                (72, "Read search progress, candidate status, and detailed statistics. You can select and copy text."),
                (74, "Pick a completed or partial route from this search. The winner is listed first."),
                (75, "Continue optimizing the selected route with Beam or Wave. Each pass uses the Improve timer."),
                (79, "Seconds for one improvement pass, from 1 to 86400. Change between passes without restarting the search. Applies to the whole route."),
                (80, CrossingHelp),
                (76, "Replay even a partial route. Compare in-game and predicted checkpoints in Results. Progress stops at the first death. Cancel / discard preview returns to the original TAS."),
                (3, "Defaults to the paused TAS frame. Type an earlier frame to seek there in game before searching. All earlier inputs are kept."),
                (4, "Follow the TAS cursor again. Search starts from the paused game state without simulating earlier inputs."),
                (35, "Place the finish and any ordered checkpoints on the map. The last point is the finish."),
                (32, "Beam balances exploration with route refinement. Wave shifts input blocks and compares tied routes with two or more workers. Exhaustive input chain tests the hold lengths you supply."),
                (33, "For Exhaustive input chain. Separate segments with semicolons. R+J:1-6 tests right plus jump held for 1 to 6 frames."),
                (6, "Maximum length of the replacement section, in recorded TAS frames. With Allow extra frames on, this becomes the target plus the allowance in Advanced options."),
                (86, "Beam and Wave estimate frames from the map, speed and TAS FPS. The limit grows as needed, up to 20,000 frames for the section. Turn off to set a manual limit."),
                (8, "Time the search may spend in seconds. With Time per checkpoint checked, this budget applies to each leg."),
                (50, "Allow routes beyond the frame target. Change the extra-frame allowance in Advanced options."),
                (53, "Give each checkpoint its own time budget. Enable this to keep alternate arrivals or score by looking ahead."),
                (21, "Allow a jump input. This also supplies the jump input for wallclips."),
                (22, "Allow the solver to spend an extra air jump when the player has one."),
                (23, "Allow dash inputs when the player has a dash available. Turning Dash off also unchecks Try Pauslifts."),
                (24, "Allow the unlocked wall-jump ability."),
                (58, "Allow vertical and diagonal dashes when Omni dash is unlocked."),
                (59, "Allow a dash to swap the active block set when Block swap is unlocked."),
                (60, "Allow routes that touch unlocked dash or air-jump refill orbs."),
                (61, "Allow interaction with unlocked zipper platforms, which move when touched."),
                (63, "Beam and Wave try wallclips and quick turn-out-and-back sequences for a repeat clip. Requires Jump and the game-code simulator."),
                (85, "Favor horizontal speed toward the next checkpoint based on current upgrades. Try supers, chained Omni Dash bounces and fast landings. The fastest valid finish still wins."),
                (84, "Enable Dash in Beam or Wave. Once the player has a dash available, try turning during the dash freeze and pausing to climb. Unavailable in VMAN because Pause exits the run."),
                (77, "Add up to five seconds when a wallclip or repeat clip could help reach an unmet checkpoint. With Time per checkpoint, each checkpoint can get one extension."),
                (52, "Extra recorded frames the entire route may use above the target. Requires Allow extra frames."),
                (54, "Evaluate a short continuation toward the next point to score arrivals. Those preview inputs stay out of the route."),
                (55, "Maximum number of frames to preview after each checkpoint for lookahead scoring."),
                (65, "Number of different arrivals to consider for the next checkpoint. More arrivals share the same per-checkpoint time budget."),
                (10, "Number of CPU workers, from 1 to 32. In Wave, every second worker skips tied routes that fall behind. More workers can increase CPU and memory use."),
                (14, "Preferred action length for Beam. It also explores other input timings."),
                (34, "Let idle Beam workers take queued work from other workers. This can change how efficiently a search uses the CPU."),
                (57, "Screen Beam candidates with Vulkan, falling back to OpenCL if needed. The CPU simulates shortlisted inputs with game physics."),
                (81, "Use Vulkan for static collisions, checkpoint scoring and three generations of input search. The CPU replays finalists. Choose either this mode or GPU Assist."),
                (82, "Click to cycle between 16,384, 32,768 and 65,536 trials per generation. Smaller batches return candidates sooner and use less GPU time."),
                (26, "Search the selected section outside the game. Your TAS changes only when you apply a verified route with Save edits."),
                (27, "Stop the active search or dismiss the current candidate preview."),
                (28, "Replay the candidate in IGTAP and check that it reaches the required points in order."),
                (29, "Stage the verified inputs as a draft. Save edits applies the draft. Discard keeps the original route."));
            Fonts(); SelectPage(0); _initialised = false; Refresh();
            Send(new Command { Action = "searchOpen" });
            if (_visible) N.ShowWindow(_handle, 5);
        }
        private void Add(int id, string kind, string value, bool check = false)
        {
            uint style = kind == "COMBOBOX" ? 0x00200003u : kind == "EDIT" ? id == 30 ? 0x00A00844u : 0x00800080u : kind == "BUTTON" ? check ? 3u : 11u : 0u;
            var handle = N.CreateWindowEx(0, kind, value, 0x50010000 | style, 0, 0, 1, 1, _handle, new IntPtr(id), N.GetModuleHandle(null), IntPtr.Zero);
            if (handle == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            _controls[id] = handle;
            if (check) { N.SetWindowTheme(handle, "", ""); N.SendMessage(handle, 0xF1, new IntPtr(1), IntPtr.Zero); }
            if (kind == "EDIT" && id != 30) N.SendMessage(handle, 0xC5, new IntPtr(32), IntPtr.Zero);
        }
        private void Fonts()
        {
            _theme.Scale(_scale); _tooltips?.Scale(_scale);
            foreach (var control in _controls)
                N.SendMessage(control.Value, 0x30, control.Key == 1 || control.Key == 16 || control.Key == 73 || control.Key == 20 || control.Key == 40
                    ? _theme.Title : control.Key == 30 ? _theme.Mono : _theme.Normal, IntPtr.Zero);
        }

        private void SelectPage(int page)
        {
            _tooltips?.Hide();
            _page = page; _scroll = 0;
            _manualFrameFields = null;
            for (int i = 0; i < Pages.Length; i++)
                foreach (int id in Pages[i]) N.ShowWindow(_controls[id], i == page && id != 33 ? 8 : 0);
            ShowInputChain();
            RefreshFrameControls();
            Layout();
        }

        private void ShowInputChain() => N.ShowWindow(_controls[33], _page == 0 &&
            N.SendMessage(_controls[32], 0x147, IntPtr.Zero, IntPtr.Zero).ToInt32() == 1 ? 8 : 0);
        private void Layout(int? offset = null)
        {
            if (_controls.Count == 0 || _handle == IntPtr.Zero) return;
            N.GetClientRect(_handle, out var rect);
            if (rect.Right <= 0 || rect.Bottom <= 0) return;
            int viewport = (int)(rect.Bottom / _scale), h = Math.Max(650, viewport);
            int position = Math.Max(0, Math.Min(offset ?? _scroll, h - viewport));
            if (offset.HasValue && position == _scroll) return;
            _tooltips?.Hide();
            _scroll = position;
            var scroll = new N.Scroll { Size = (uint)Marshal.SizeOf<N.Scroll>(), Mask = 7, Min = 0, Max = h - 1, Page = (uint)Math.Max(1, viewport), Position = _scroll };
            N.SetScrollInfo(_handle, 1, ref scroll, true);
            // Showing or hiding the scrollbar also changes the client width.
            N.GetClientRect(_handle, out rect);
            int w = (int)(rect.Right / _scale), half = (w - 48) / 2;
            var moves = new List<(IntPtr Window, int X, int Y, int Width, int Height, uint Visibility)>(_controls.Count);
            void Move(int id, int x, int y, int width, int height) => moves.Add((_controls[id],
                (int)(x * _scale), (int)((y - _scroll) * _scale), Math.Max(1, (int)(width * _scale)), Math.Max(1, (int)(height * _scale)), 0));

            int right = w - half - 20;
            int tabWidth = (w - 56) / 3;
            for (int i = 0; i < 3; i++) Move(70 + i, 20 + i * (tabWidth + 8), 16, tabWidth, 34);

            Move(1, 20, 69, half, 30);
            Move(2, 20, 110, 108, 26); Move(3, 132, 106, 90, 30); Move(4, 232, 106, half - 212, 30);
            Move(35, right, 106, half, 30);
            Move(15, 20, 148, w - 40, 42);
            Move(16, 20, 202, w - 40, 30);
            Move(17, 20, 246, 108, 26); Move(32, 132, 242, half - 112, 145); Move(33, right, 242, half, 29);
            Move(7, right, 290, 200, 28); Move(8, w - 105, 286, 85, 30);
            Move(86, 20, 286, half, 28); Move(53, right, 328, half, 28);
            Move(5, 20, 328, 155, 28); Move(6, half - 65, 324, 85, 30);
            Move(50, 20, 366, half, 28);
            Move(18, 20, 411, w - 40, 52);

            Move(20, 20, 69, half, 30); Move(85, right, 69, half, 28); Move(25, 20, 104, w - 40, 28);
            for (int i = 0; i < UpgradeControls.Length; i++)
            {
                int x = 20 + i * (w - 40) / 4;
                Move(21 + i, x, 138, (w - 40) / 4, 26);
                Move(UpgradeControls[i].Id, x, 167, (w - 40) / 4, 26);
            }
            Move(63, 20, 198, half / 2, 28); Move(84, 20 + half / 2, 198, half / 2, 28);
            Move(77, 20, 228, half, 28);
            Move(62, right, 201, half, 56);
            Move(73, 20, 266, half, 30); Move(40, right, 266, half, 30);
            Move(51, 20, 309, 188, 28); Move(52, half - 65, 306, 85, 30);
            Move(64, 20, 349, 188, 28); Move(65, half - 65, 346, 85, 30);
            Move(54, 20, 387, half - 98, 28); Move(55, half - 65, 386, 85, 30);
            Move(9, right, 309, 180, 28); Move(10, w - 105, 306, 85, 30);
            Move(13, right, 349, 180, 28); Move(14, w - 105, 346, 85, 30);
            Move(57, right, 386, half, 28); Move(34, 20, 426, half, 28);
            Move(81, right, 426, half - 145, 28); Move(82, w - 158, 423, 138, 30);
            Move(83, 20, 468, w - 40, 68);

            Move(74, 20, 71, w - 544, 200);
            Move(76, w - 512, 71, 156, 31);
            Move(78, w - 344, 76, 92, 26); Move(79, w - 252, 71, 68, 31);
            Move(75, w - 172, 71, 152, 31);
            Move(45, 20, 114, w - 212, 26); Move(80, w - 172, 110, 152, 26);
            Move(30, 20, 144, w - 40, h - 318);
            Move(66, 20, h - 165, w - 40, 22); Move(31, 20, h - 141, w - 40, 53);
            Move(26, 20, h - 82, half, 33); Move(27, right, h - 82, half, 33);
            Move(28, 20, h - 42, half, 33); Move(29, right, h - 42, half, 33);

            N.PositionChildren(moves);
            N.RepaintLayout(_handle);
        }
        private IntPtr Procedure(IntPtr hwnd, uint message, IntPtr wp, IntPtr lp)
        {
            try
            {
                switch (message)
                {
                    case 0x10: N.DestroyWindow(hwnd); return IntPtr.Zero;
                    case 0x2: _tooltips?.Dispose(); _tooltips = null; _listedRoutes = null; _map?.Dispose();_map=null;_handle = IntPtr.Zero; _controls.Clear(); _text.Clear(); return IntPtr.Zero;
                    case 0x24:
                        var size = Marshal.PtrToStructure<N.MinMax>(lp); size.MinTrack.X = (int)(820 * _scale); size.MinTrack.Y = (int)(600 * _scale);
                        Marshal.StructureToPtr(size, lp, false); return IntPtr.Zero;
                    case 0x5: if (_windowSize.ClientSizeChanged(lp)) Layout(); return IntPtr.Zero;
                    case N.WindowPosChanging: return N.PrepareWindowPosition(hwnd, wp, lp);
                    case N.EnterSizeMove: _windowSize.BeginDrag(); return IntPtr.Zero;
                    case N.ExitSizeMove: _windowSize.EndDrag(hwnd); return IntPtr.Zero;
                    case 0x20A: Layout(_scroll - Math.Sign((short)((wp.ToInt64() >> 16) & 0xffff)) * 60); return IntPtr.Zero;
                    case 0x115:
                        var info = new N.Scroll { Size = (uint)Marshal.SizeOf<N.Scroll>(), Mask = 0x17 };
                        if (!N.GetScrollInfo(hwnd, 1, ref info)) return IntPtr.Zero;
                        int code = (int)(wp.ToInt64() & 0xffff);
                        int target = code switch
                        {
                            0 => _scroll - 30,
                            1 => _scroll + 30,
                            2 => _scroll - (int)info.Page,
                            3 => _scroll + (int)info.Page,
                            4 => (int)((wp.ToInt64() >> 16) & 0xffff),
                            5 => info.Track,
                            6 => info.Min,
                            7 => info.Max,
                            _ => _scroll
                        };
                        Layout(target); return IntPtr.Zero;
                    case 0x2E0:
                        _scale = (wp.ToInt64() & 0xffff) / 96f; var rect = Marshal.PtrToStructure<N.Rect>(lp);
                        Fonts();
                        N.SetWindowPos(hwnd, IntPtr.Zero, rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top,
                            N.NoZOrder | N.NoActivate | N.NoCopyBits);
                        Layout(); return IntPtr.Zero;
                    case 0x111:
                        int id = (int)(wp.ToInt64() & 0xffff), notification = (int)((wp.ToInt64() >> 16) & 0xffff);
                        if (id == 3 && notification == 0x300) _followCursor = false; // EN_CHANGE
                        if (id == 79 && notification == 0x300) _map?.SetTimer(Text(79));
                        if (notification == 0) Click(id);
                        if (id == 32 && notification == 1) { ShowInputChain(); RefreshPauslifts(); RefreshFrameControls(); }
                        if (id == 74 && notification == 1 && _channel.Latest is Snapshot snapshot)
                        {
                            _map?.SelectRoute(_listedRoutes, SelectedRouteIndex);
                            RefreshRoutes(snapshot.Search);
                        }
                        return IntPtr.Zero;
                    case 0x2B:
                        var item = Marshal.PtrToStructure<N.DrawItem>(lp); _theme.Button(item, item.Id == 26 || item.Id == 29, item.Id == 70 + _page, item.Id == 27); return new IntPtr(1);
                    case 0x133: case 0x134: case 0x135: case 0x138:
                        uint color = message == 0x133 || message == 0x134 ? NativeTheme.Input : NativeTheme.Back;
                        N.SetBkColor(wp, color); N.SetTextColor(wp, NativeTheme.Text); return _theme.Brush(color);
                    case 0x14: return new IntPtr(1);
                    case 0xF:
                        var dc = N.BeginPaint(hwnd, out var paint); N.GetClientRect(hwnd, out var area);
                        N.FillRect(dc, ref area, _theme.Brush(NativeTheme.Back)); N.EndPaint(hwnd, ref paint); return IntPtr.Zero;
                }
            }
            catch (Exception e) { _localError = e.Message; }
            return N.DefWindowProc(hwnd, message, wp, lp);
        }
        private bool Checked(int id) => N.SendMessage(_controls[id], 0xF0, IntPtr.Zero, IntPtr.Zero).ToInt32() == 1;
        private string Text(int id) { var s = new StringBuilder(1024); N.GetWindowText(_controls[id], s, s.Capacity); return s.ToString(); }
        private void Text(int id, string value)
        {
            var control = _controls[id];
            if ((_text.TryGetValue(id, out var old) && old == value) || (id == 30 && N.GetFocus() == control)) return;
            int line = id == 30 ? N.SendMessage(control, 0xCE, IntPtr.Zero, IntPtr.Zero).ToInt32() : 0;
            N.SetWindowText(control, value);
            if (line > 0) N.SendMessage(control, 0xB6, IntPtr.Zero, new IntPtr(line));
            _text[id] = value;
        }
        private int Number(int id, int minimum, int maximum)
        { if (!SearchFiles.TryInt(Text(id), minimum, maximum, out int value)) throw new ArgumentException("Enter a whole number between " + minimum + " and " + maximum + "."); return value; }
        private int _gpuBatchSize = 16384;
        private void SetGpuBatch(int value)
        {
            _gpuBatchSize = value;
            Text(82, "Batch: " + value.ToString("N0", CultureInfo.InvariantCulture));
        }
        private SearchOptions Options(bool improvement = false)
        {
            var current = _channel.Latest.Search.Options.Copy();
            current.StartFrame = Number(3, 0, _channel.Latest.Frames);
            int mode=N.SendMessage(_controls[32],0x147,IntPtr.Zero,IntPtr.Zero).ToInt32();
            current.Mode = mode==2 ? "wave" : mode==1 ? "chain" : "beam"; current.Chain = Text(33);
            current.AutomaticFrames = mode != 1 && Checked(86);
            if (!current.UseAutomaticFrames) current.Horizon = Number(6, 1, 20000);
            if (!improvement) current.Seconds = Number(8, 1, 86400);
            current.Workers = Number(10, 1, 32); current.ChunkFrames = Number(14, 1, 30);
            current.UseFrameTarget=!current.UseAutomaticFrames && Checked(50);current.SecondsPerCheckpoint=Checked(53);current.UseCheckpointLookahead=current.SecondsPerCheckpoint&&Checked(54);
            if(current.UseFrameTarget)current.FrameAllowance=Number(52,0,20000);
            if(current.UseCheckpointLookahead)current.CheckpointLookaheadFrames=Number(55,1,20000);
            if(current.SecondsPerCheckpoint)current.CheckpointArrivals=Number(65,1,8);
            current.ExperimentalWorkStealing=Checked(34);
            current.GpuSearch = current.Mode == "beam" && _channel.Latest.Search.GpuSearchSupported && Checked(81);
            current.GpuAssist = current.GpuSearch || current.Mode == "beam" && _channel.Latest.Search.GpuSupported && Checked(57);
            current.GpuBatchSize = _gpuBatchSize;
            current.Abilities = (Checked(21) ? SearchAbilities.Jump : 0) | (Checked(22) ? SearchAbilities.AirJump : 0) |
                (Checked(23) ? SearchAbilities.Dash : 0) | (Checked(24) ? SearchAbilities.WallJump : 0);
            current.GlitchPolicy = WallclipAvailable(mode) && Checked(63) ? SearchOptions.WallclipPolicy : "none";
            current.ExtraWallclipTime = current.TryWallclips && Checked(77);
            current.TryPauslifts = PausliftAvailable(mode) && Checked(84);
            current.MaintainMomentum = Checked(85);
            current.DisabledUpgrades = SearchUpgrades.None;
            foreach (var control in UpgradeControls)
                if (!Checked(control.Id)) current.DisabledUpgrades |= control.Upgrade;
            current.Validate(_channel.Latest.Frames); return current;
        }
        private void Click(int id)
        {
            switch (id)
            {
                case 23: RefreshPauslifts(); break;
                case 50: case 86: RefreshFrameControls(); break;
                case 70: case 71: case 72: SelectPage(id - 70); break;
                case 57: case 81:
                    if (Checked(id)) N.SendMessage(_controls[id == 57 ? 81 : 57], 0xF1, IntPtr.Zero, IntPtr.Zero);
                    break;
                case 82: SetGpuBatch(_gpuBatchSize == 65536 ? 16384 : _gpuBatchSize * 2); break;
                case 75: case 76:
                    int selected = SelectedRouteIndex;
                    var result = _channel.Latest?.Search.Result;
                    if (result != null && ReferenceEquals(result.Routes, _listedRoutes) && result.RouteInputs(selected)?.Length > 0)
                    {
                        if (id == 75) ImproveRoute(result.JobId, selected);
                        else Send(new Command { Action = "searchReplayRoute", Name = result.JobId, Start = selected });
                    }
                    break;
                case 4: FollowCursor(_channel.Latest?.Cursor ?? 0); break;
                case 26:
                    var options=Options();
                    if(options.Checkpoints.Length==0)throw new ArgumentException("Place a finish point on the checkpoint map first.");
                    Send(new Command { Action = "searchStart", SearchOptions = options });
                    if (_localError.Length == 0) SelectPage(2);
                    break;
                case 27: Send(new Command { Action = "searchCancel" }); break;
                case 28: RequireMatchingOptions(); Send(new Command { Action = "searchVerify" }); break;
                case 29: RequireMatchingOptions(); Send(new Command { Action = "searchAccept" }); break;
                case 80: _map?.SetAvoidCrossings(Checked(80)); break;
                case 35:
                    _map ??= new NativeCheckpointMap(_channel, _handle, _visible, ImproveRoute, SelectRouteFromMap,
                        value => { if (Text(79) != value) N.SetWindowText(_controls[79], value); },
                        enabled => N.SendMessage(_controls[80], 0xF1, new IntPtr(enabled ? 1 : 0), IntPtr.Zero));
                    _map.Open();
                    _map.SetTimer(Text(79));
                    _map.SetAvoidCrossings(Checked(80));
                    _map.SelectRoute(_listedRoutes, SelectedRouteIndex);
                    break;
            }
        }
        private void FollowCursor(int frame)
        {
            if (_followCursor && _followedFrame == frame) return;
            N.SetWindowText(_controls[3], frame.ToString(CultureInfo.InvariantCulture));
            // SetWindowText sends EN_CHANGE synchronously, including for our own writes.
            _followedFrame = frame;
            _followCursor = true;
        }
        private void ImproveRoute(string jobId, int index)
        {
            var options = Options(improvement: true);
            if (options.Mode == "chain") throw new InvalidOperationException("Choose Beam or Wave in Search setup first.");
            Send(new Command { Action = "searchImprove", Name = jobId, Start = index, SearchOptions = options,
                ImprovementSeconds = Number(79, 1, 86400), AvoidCrossings = Checked(80) });
            if (_localError.Length == 0) SelectPage(2);
        }
        private void RequireMatchingOptions()
        {
            if (SearchFiles.Hash(Options(_channel.Latest.Search.ImprovingRoute)) != SearchFiles.Hash(_channel.Latest.Search.Options))
                throw new InvalidOperationException("These controls changed. Start a new search before verifying or accepting a candidate.");
        }
        private void Send(Command command) { _localError = _channel.Send(command) ? "" : "The Studio command queue is unavailable."; }
        public void Refresh()
        {
            _tooltips?.Refresh();
            _map?.Refresh();
            if (_handle == IntPtr.Zero || _channel.Latest == null) return;
            var snapshot = _channel.Latest; var search = snapshot.Search; var options = search.Options; var result = search.Result;
            RefreshRoutes(search);
            string title="Tas Studio - Path finder - "+snapshot.LoadedMap;
            if(title!=_windowTitle){N.SetWindowText(_handle,title);_windowTitle=title;}
            if (!_initialised)
            {
                foreach (var value in new[] { (3, result.JobId.Length > 0 ? options.StartFrame : snapshot.Cursor), (6, options.Horizon), (8, options.Seconds), (10, options.Workers), (14, options.ChunkFrames) })
                    N.SetWindowText(_controls[value.Item1], value.Item2.ToString(CultureInfo.InvariantCulture));
                _initialised = true;
                N.SetWindowText(_controls[79], search.ImprovementSeconds.ToString(CultureInfo.InvariantCulture));
                N.SendMessage(_controls[80], 0xF1, new IntPtr(search.AvoidCrossings ? 1 : 0), IntPtr.Zero);
                _followedFrame = snapshot.Cursor;
                _followCursor = result.JobId.Length == 0 || options.StartFrame == snapshot.Cursor;
                for (int i = 0; i < 4; i++) N.SendMessage(_controls[21 + i], 0xF1, new IntPtr(((int)options.Abilities & (1 << i)) != 0 ? 1 : 0), IntPtr.Zero);
                foreach (var control in UpgradeControls)
                    N.SendMessage(_controls[control.Id], 0xF1, new IntPtr((options.DisabledUpgrades & control.Upgrade) == 0 ? 1 : 0), IntPtr.Zero);
                // UI order is Jump, Air jump, Dash, Wall jump: it matches the flag bits.
                N.SendMessage(_controls[32], 0x14E, new IntPtr(options.Mode == "wave" ? 2 : options.Mode == "chain" ? 1 : 0), IntPtr.Zero);
                N.SetWindowText(_controls[33], options.Chain);
                N.SendMessage(_controls[34],0xF1,new IntPtr(options.ExperimentalWorkStealing?1:0),IntPtr.Zero);
                N.SendMessage(_controls[57],0xF1,new IntPtr(options.GpuAssist && !options.GpuSearch && search.GpuSupported ? 1 : 0),IntPtr.Zero);
                N.SendMessage(_controls[81],0xF1,new IntPtr(options.GpuSearch && search.GpuSearchSupported ? 1 : 0),IntPtr.Zero);
                SetGpuBatch(options.GpuBatchSize);
                N.SendMessage(_controls[63],0xF1,new IntPtr(options.TryWallclips ? 1 : 0),IntPtr.Zero);
                N.SendMessage(_controls[84],0xF1,new IntPtr(options.TryPauslifts ? 1 : 0),IntPtr.Zero);
                N.SendMessage(_controls[85],0xF1,new IntPtr(options.MaintainMomentum ? 1 : 0),IntPtr.Zero);
                N.SendMessage(_controls[86],0xF1,new IntPtr(options.AutomaticFrames ? 1 : 0),IntPtr.Zero);
                N.SendMessage(_controls[77], 0xF1, new IntPtr(options.UseWallclipTime ? 1 : 0), IntPtr.Zero);
                foreach(var setting in new[]{(50,options.UseFrameTarget),(53,options.SecondsPerCheckpoint),(54,options.UseCheckpointLookahead)})N.SendMessage(_controls[setting.Item1],0xF1,new IntPtr(setting.Item2?1:0),IntPtr.Zero);
                N.SetWindowText(_controls[52],options.FrameAllowance.ToString(CultureInfo.InvariantCulture));N.SetWindowText(_controls[55],options.CheckpointLookaheadFrames.ToString(CultureInfo.InvariantCulture));
                N.SetWindowText(_controls[65],options.CheckpointArrivals.ToString(CultureInfo.InvariantCulture));
                ShowInputChain();
            }
            if (_followCursor && search.CanStart && !search.Preview) FollowCursor(snapshot.Cursor);
            Text(62, UnlockText(snapshot));
            Text(15, LevelPair.Linked(options.Checkpoints) ? $"Level {options.Checkpoints[0].Gate.Course}  /  {options.Checkpoints.Length-2} intermediate checkpoints  /  Finish trigger" :
                options.Checkpoints.Length==0?"Choose a level start or place a finish on the checkpoint map.":options.Checkpoints.Length+" checkpoints. Last point is the finish.");
            Text(7,Checked(53)?"Seconds per checkpoint":"Search time (seconds)");
            string progress = search.Busy ? "  |  " + result.Seconds.ToString("0.0", CultureInfo.InvariantCulture) + " s elapsed" : "";
            Text(66, result.Status + progress);
            bool staged = options.SecondsPerCheckpoint && !search.ImprovingRoute;
            int timeBudget = (search.ImprovingRoute ? search.ImprovementSeconds :
                options.Seconds * (staged ? Math.Max(1, result.CheckpointCount) : 1)) + result.WallclipExtraSeconds;
            int savedFrames = result.ImprovementBaselineFrames - result.BestFrames;
            string comparison = result.ImprovementBaselineFrames > 0 && result.BestFrames >= 0
                ? "\r\nSelected " + result.ImprovementBaselineFrames + " frames | Result " + result.BestFrames + " frames | Saved " +
                    savedFrames + " frames (" + (savedFrames / (double)snapshot.Fps).ToString("0.000", CultureInfo.InvariantCulture) + " s)" : "";
            bool hasReplay = search.RouteReplayStatus.Length > 0;
            string depth = options.UseAutomaticFrames
                ? "Deepest attempt " + result.Depth + " frames" + (result.EstimatedFrames > 0
                    ? "\r\nAuto estimate " + result.EstimatedFrames + " | Current limit " + result.ActiveFrameLimit + " frames | Expansions " + result.FrameExpansions
                    : " | Automatic frame target")
                : "Depth " + result.Depth + " / " + options.FrameLimit + " frames" + (options.UseFrameTarget ? " (target " + options.Horizon + ")" : "");
            string stage = result.ActiveCheckpoint == 0 && result.Finished
                ? (result.Inputs.Length > 0 ? "Route complete" : "Search finished")
                : "Point " + result.ActiveCheckpoint + " / " + result.CheckpointCount;
            Text(30, "Status: " + result.Status + "\r\n" +
                (hasReplay ? search.RouteReplayStatus + "\r\n" :
                    (result.NativeProgress ? "In-game" : "Predicted") +
                    " checkpoints " + result.CheckpointsReached+" / "+(result.CheckpointCount > 0 ? result.CheckpointCount : Math.Max(1, options.Checkpoints.Length))+" | ") +
                depth + (options.UseAutomaticFrames ? "\r\nEvaluations " : " | Evaluations ") + result.Evaluated + " | Simulated frames " + result.SimulatedFrames +
                "\r\nElapsed " + result.Seconds.ToString("0.0", CultureInfo.InvariantCulture) + " s | Search budget " + timeBudget + " s | PUs " + result.Pus + " | Unsupported rollouts " + result.Unsupported +
                (staged?"\r\n"+stage+" | Stage "+result.StageSeconds.ToString("0.0",CultureInfo.InvariantCulture)+" / "+(options.Seconds + result.StageWallclipExtraSeconds)+" s | Committed "+result.CommittedFrames+" frames | Stage best "+(result.StageBestFrames<0?"--":result.StageBestFrames.ToString())+" frames":"")+
                (staged&&options.UseCheckpointLookahead?"\r\nLookahead work "+result.LookaheadSimulatedFrames+" frames | Score "+(result.BestScore==double.MaxValue?"--":result.BestScore.ToString("0.0",CultureInfo.InvariantCulture))+(result.LookaheadDistance==double.MaxValue?"":" | Next distance "+result.LookaheadDistance.ToString("0.0",CultureInfo.InvariantCulture)):"")+
                (result.Seconds > 0 ? " | " + (result.SimulatedFrames / result.Seconds).ToString("0", CultureInfo.InvariantCulture) + " sim frames/s" : "") +
                "\r\nBest " + (result.BestFrames < 0 ? "--" : result.BestFrames + " frames") + " | Nearest " + (result.NearestDistance == double.MaxValue ? "--" : result.NearestDistance.ToString("0.0", CultureInfo.InvariantCulture)) +
                " | " + result.Verification +
                (search.Preview ? " | Native frame " + snapshot.Cursor + " / " + snapshot.Frames : "") +
                (result.ChainCombinations > 0 ? "\r\nChain combinations: up to " + result.ChainCombinations : "") +
                comparison +
                (result.SelectedCrossings.HasValue ? "\r\nSelf-crossings | Selected " + result.SelectedCrossings +
                    " | Result " + (result.ResultCrossings?.ToString() ?? "--") + " | Loop edits proposed " + result.CrossingEdits +
                    (result.CrossingScanLimited ? " (partial scan)" : "") : "") +
                (options.TryWallclips ? "\r\nWallclip trials " + result.WallclipTrials : "") +
                (result.WallclipExtraSeconds > 0 ? " | Wallclip time added +" + result.WallclipExtraSeconds + " s" : "") +
                (options.TryPauslifts ? "\r\nPauslift trials " + result.PausliftTrials : "") +
                (result.Algorithm=="wave" ? "\r\nArchive cells " + result.ArchiveCells + " | Splices " + result.Splices + " | Cached states " + result.StateHits + " / replays " + result.StateReplays +
                    "\r\nBlock shifts " + result.WaveShifts + " | Plateau changes " + result.PlateauDrifts + " | Ties behind " + result.WaveTiesBehind :
                 result.Algorithm=="beam" ? "\r\nArchive cells " + result.ArchiveCells + " | Refinements " + result.Refinements + " | Splices " + result.Splices +
                    "\r\nSnapshot hits " + result.StateHits + " | Restored frames " + result.ReplayFrames + " | Cache " + (result.CacheBytes / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture) + " MiB" +
                    "\r\nScheduling: " + result.Scheduling + " | Tasks " + result.WorkerTasks + " | Stolen " + result.StolenTasks : "") +
                (string.IsNullOrEmpty(result.GpuStatus) ? "\r\nGPU | " + search.GpuCompatibility :
                    (options.GpuSearch ? "\r\n" : "\r\nGPU Assist | ") + result.GpuStatus + " | Screened " + result.GpuRollouts + " | CPU checks " + result.GpuProposals) +
                (hasReplay ? "" : "\r\n" + result.Message));
            Text(31, _localError.Length > 0 ? _localError : snapshot.Error);
            N.EnableWindow(_controls[26], search.CanStart&&options.Checkpoints.Length>0); N.EnableWindow(_controls[28], !search.Busy && !search.Preview && result.Inputs.Length > 0);
            N.EnableWindow(_controls[29], search.CanAccept);
            foreach (int id in new[] { 3, 4, 8, 10, 14, 21, 22, 23, 24, 32, 33, 34,53 })
                N.EnableWindow(_controls[id], !search.Busy && !search.Preview);
            bool editable=!search.Busy&&!search.Preview;
            foreach (var control in UpgradeControls) N.EnableWindow(_controls[control.Id], editable);
            int mode = N.SendMessage(_controls[32], 0x147, IntPtr.Zero, IntPtr.Zero).ToInt32();
            bool beam = mode == 0;
            bool wallclips = editable && WallclipAvailable(mode);
            N.EnableWindow(_controls[63], wallclips);
            RefreshPauslifts();
            N.EnableWindow(_controls[85], editable && (mode != 1 || Checked(53)));
            N.EnableWindow(_controls[77], wallclips && Checked(63));
            if (!search.GpuSupported && Checked(57))
                N.SendMessage(_controls[57], 0xF1, IntPtr.Zero, IntPtr.Zero);
            N.EnableWindow(_controls[57], editable && beam && search.GpuSupported);
            if (!search.GpuSearchSupported && Checked(81))
                N.SendMessage(_controls[81], 0xF1, IntPtr.Zero, IntPtr.Zero);
            N.EnableWindow(_controls[81], editable && beam && search.GpuSearchSupported);
            N.EnableWindow(_controls[82], editable && beam && search.GpuSearchSupported && Checked(81));
            Text(83, !beam ? "GPU modes are available for Beam search." : search.GpuCompatibility +
                (Checked(81) ? "\r\nStatic terrain on GPU. Game physics and route checks on CPU. Enable Try wallclips for climbing." : ""));
            RefreshFrameControls();
            N.EnableWindow(_controls[54],editable&&Checked(53));N.EnableWindow(_controls[55],editable&&Checked(53)&&Checked(54));
            N.EnableWindow(_controls[65],editable&&Checked(53));
        }
        private void RefreshFrameControls()
        {
            var search = _channel.Latest?.Search;
            bool editable = search != null && !search.Busy && !search.Preview;
            bool chain = N.SendMessage(_controls[32], 0x147, IntPtr.Zero, IntPtr.Zero).ToInt32() == 1;
            bool auto = !chain && Checked(86);
            if (_page == 0 && _manualFrameFields != !auto)
            {
                _manualFrameFields = !auto;
                foreach (int id in new[] { 5, 6, 50 }) N.ShowWindow(_controls[id], auto ? 0 : 8);
            }
            N.EnableWindow(_controls[86], editable && !chain);
            N.EnableWindow(_controls[6], editable && !auto);
            N.EnableWindow(_controls[50], editable && !auto);
            N.EnableWindow(_controls[52], editable && !auto && Checked(50));
            Text(5, Checked(50) ? "Target frames" : "Maximum frames");
            Text(18, auto ? "Path finder estimates the route length and expands it as needed. Set the search time above."
                : chain ? "Exhaustive search uses the input chain and manual frame limit."
                : "Use Advanced options for movement, checkpoint scoring, and worker settings.");
        }
        private bool WallclipAvailable(int mode) => mode != 1 && Checked(21) && _channel.Latest.Search.GameCodeAvailable;
        private bool PausliftAvailable(int mode) => mode != 1 && Checked(23) && _channel.Latest.Search.GameCodeAvailable && !_channel.Latest.Search.Vman;

        private void RefreshPauslifts()
        {
            // Removing permission to dash clears the opt-in. A busy search only locks the controls.
            if (!Checked(23) && Checked(84))
                N.SendMessage(_controls[84], 0xF1, IntPtr.Zero, IntPtr.Zero);
            var search = _channel.Latest?.Search;
            int mode = N.SendMessage(_controls[32], 0x147, IntPtr.Zero, IntPtr.Zero).ToInt32();
            N.EnableWindow(_controls[84], search != null && !search.Busy && !search.Preview && PausliftAvailable(mode));
        }

        private int SelectedRouteIndex => N.SendMessage(_controls[74], 0x147, IntPtr.Zero, IntPtr.Zero).ToInt32();

        private void SelectRouteFromMap(SearchRoutePreview[] routes, int index)
        {
            var search = _channel.Latest?.Search;
            if (search == null || !ReferenceEquals(routes, search.Result.Routes)) return;
            RefreshRoutes(search);
            N.SendMessage(_controls[74], 0x14E, new IntPtr(index), IntPtr.Zero);
            RefreshRouteButtons(search);
        }

        private void RefreshRoutes(SearchView search)
        {
            var combo = _controls[74];
            var routes = search.Result.Routes;
            if (!ReferenceEquals(routes, _listedRoutes))
            {
                _listedRoutes = routes;
                N.SendMessage(combo, 0x14B, IntPtr.Zero, IntPtr.Zero);
                for (int i = 0; i < routes.Length; i++)
                {
                    var route = routes[i];
                    string name = route.Winner ? "Winner" : route.SelectedSeed ? "Original selection" : "Run " + (i + 1);
                    N.SendText(combo, 0x143, IntPtr.Zero, $"{name} · {route.Frames} frames · {route.Checkpoints}/{search.Result.CheckpointCount} predicted");
                }
                N.SendMessage(combo, 0x14E, new IntPtr(routes.Length == 0 ? -1 : 0), IntPtr.Zero);
            }
            RefreshRouteButtons(search);
        }

        private void RefreshRouteButtons(SearchView search)
        {
            bool hasInputs = search.Result.RouteInputs(SelectedRouteIndex)?.Length > 0;
            N.EnableWindow(_controls[75], search.CanStart && search.Result.Finished && hasInputs);
            N.EnableWindow(_controls[76], search.CanReplayRoute && hasInputs);
        }

        private string UnlockText(Snapshot snapshot)
        {
            if (!SearchFiles.TryInt(Text(3), 0, snapshot.Frames, out int frame)) return "";
            var search = snapshot.Search;
            bool atCursor = frame == snapshot.Cursor && search.CurrentUnlocks.HasValue;
            var unlocks = atCursor ? search.CurrentUnlocks : frame == search.CapturedStartFrame ? search.StartingUnlocks : null;
            if (!unlocks.HasValue) return "Start-frame unlocks are read when search starts.";
            var state = unlocks.Value;
            var labels = new List<string> { "Jump" };
            if ((state.Abilities & SearchAbilities.AirJump) != 0) labels.Add("Air jumps ×" + state.MaxAirJumps);
            if ((state.Abilities & SearchAbilities.Dash) != 0) labels.Add("Dashes ×" + state.MaxDashes);
            if ((state.Abilities & SearchAbilities.WallJump) != 0) labels.Add("Wall jump");
            foreach (var control in UpgradeControls)
                if ((state.Upgrades & control.Upgrade) != 0) labels.Add(control.Label);
            if (state.Light) labels.Add("Player light");
            if (state.Teleporters) labels.Add("Teleporters (playback only)");
            return (atCursor ? "Unlocked at frame " : "Unlocked at last search start, frame ") + frame + " · " + string.Join(", ", labels);
        }

        public void Dispose()
        {
            _map?.Dispose();_map=null;
            if (_handle != IntPtr.Zero) N.DestroyWindow(_handle);
            if (_className != null) { N.UnregisterClass(_className, N.GetModuleHandle(null)); _className = null; }
            _theme.Dispose();
        }
    }
}
