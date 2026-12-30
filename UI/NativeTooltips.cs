using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using N = Igtap.Tas.UI.NativeMethods;

namespace Igtap.Tas.UI
{
    internal sealed class NativeTooltips : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct Tool
        {
            public uint Size, Flags;
            public IntPtr Owner, Control;
            public N.Rect Bounds;
            // Version 2 layout is accepted by the common controls with or
            // without a version 6 application manifest.
            public IntPtr Instance, Text, Data;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct CommonControls { public uint Size, Classes; }
        [DllImport("comctl32.dll")] private static extern bool InitCommonControlsEx(ref CommonControls controls);
        internal static bool InitializeBars()
        {
            var common = new CommonControls { Size = (uint)Marshal.SizeOf<CommonControls>(), Classes = 0x0004 };
            return InitCommonControlsEx(ref common);
        }
        [DllImport("user32.dll", EntryPoint = "SendMessageW")]
        private static extern IntPtr ToolMessage(IntPtr hwnd, uint message, IntPtr value, ref Tool tool);
        [DllImport("user32.dll")] private static extern bool GetCursorPos(out N.Point point);
        [DllImport("user32.dll")] private static extern bool ScreenToClient(IntPtr hwnd, ref N.Point point);
        [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(N.Point point);
        [DllImport("user32.dll")] private static extern IntPtr ChildWindowFromPointEx(IntPtr hwnd, N.Point point, uint flags);

        private readonly IntPtr _owner;
        private readonly Dictionary<IntPtr, Tool> _tools = new Dictionary<IntPtr, Tool>();
        private IntPtr _popup, _hovered, _shown;
        private int _hoverSince;

        public NativeTooltips(IntPtr owner, Dictionary<int, IntPtr> controls, params (int Id, string Help)[] descriptions)
        {
            _owner = owner;
            if (!InitializeBars()) return;
            _popup = N.CreateWindowEx(0x08000008, "tooltips_class32", null, 0x80000003, 0, 0, 0, 0,
                owner, IntPtr.Zero, N.GetModuleHandle(null), IntPtr.Zero);
            if (_popup == IntPtr.Zero) return;
            Scale(Math.Max(1f, N.GetDpiForWindow(owner) / 96f));
            foreach (var description in descriptions)
            {
                IntPtr control = controls[description.Id];
                var tool = new Tool { Size = (uint)Marshal.SizeOf<Tool>(), Flags = 0x21, Owner = owner, Control = control,
                    Text = Marshal.StringToHGlobalUni(description.Help) };
                if (ToolMessage(_popup, 0x432, IntPtr.Zero, ref tool) != IntPtr.Zero) _tools.Add(control, tool);
                else Marshal.FreeHGlobal(tool.Text);
            }
        }

        public void Scale(float scale)
        {
            if (_popup != IntPtr.Zero) N.SendMessage(_popup, 0x418, IntPtr.Zero, new IntPtr((int)(370 * scale)));
        }

        public void Refresh()
        {
            if (_popup == IntPtr.Zero || !GetCursorPos(out var screen)) return;
            var window = WindowFromPoint(screen);
            IntPtr control = IntPtr.Zero;
            // Screen hit testing excludes other windows. Child hit testing includes
            // disabled controls so their help is still available.
            if ((window == _owner || N.IsChild(_owner, window)) && N.GetKeyState(1) >= 0 && N.GetKeyState(2) >= 0 && N.GetKeyState(4) >= 0)
            {
                var client = screen;
                if (ScreenToClient(_owner, ref client)) control = ChildWindowFromPointEx(_owner, client, 0x0001);
            }
            if (control != _hovered)
            {
                Hide(); _hovered = control; _hoverSince = Environment.TickCount;
            }
            if (_shown == control || !_tools.TryGetValue(control, out var tool) || unchecked(Environment.TickCount - _hoverSince) < 450) return;
            int position = ((screen.Y + 20) << 16) | ((screen.X + 12) & 0xffff);
            N.SendMessage(_popup, 0x412, IntPtr.Zero, new IntPtr(position));
            ToolMessage(_popup, 0x411, new IntPtr(1), ref tool);
            _shown = control;
        }

        public void Hide()
        {
            if (_tools.TryGetValue(_shown, out var tool)) ToolMessage(_popup, 0x411, IntPtr.Zero, ref tool);
            _hovered = _shown = IntPtr.Zero;
        }

        public void Dispose()
        {
            if (_popup != IntPtr.Zero) N.DestroyWindow(_popup);
            _popup = _hovered = _shown = IntPtr.Zero;
            foreach (var tool in _tools.Values) Marshal.FreeHGlobal(tool.Text);
            _tools.Clear();
        }
    }
}
