using System;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using Igtap.Tas.Runtime;
using Igtap.Tas.Core;
using Igtap.Tas.UI;
using Recharge.ModApi;
using UnityEngine;

namespace Igtap.Tas
{
    public sealed class TasMod : IRechargeMod
    {
        public string Id => "Tas.Studio";
        public string DisplayName => "Tas Studio";
        public Version Version => StudioVersion.Number;
        private TasSession _session;
        private GamePatches _patches;
        private LoopHooks _loop;
        private GameObject _ui;
        private TasDesktopHost _window;
        private TasLauncher _launcher;
        private TasMenuEntry _menuEntry;
        private IRechargeHost _host;
        private RepeatabilityCheck _check;
        private bool _enabled, _disablePending;
        private bool _profileAdvancing;

        public void OnLoad(IRechargeHost host)
        {
            AppDomain.CurrentDomain.AssemblyResolve += ResolveDependency;
            try { Initialize(host); }
            catch { OnUnload(); throw; }
        }
        // Delay JIT of code referencing Harmony until the sibling-DLL resolver exists.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void Initialize(IRechargeHost host)
        {
            _host = host;
            _session = new TasSession(host, Id);
            _check = new RepeatabilityCheck(_session);
            _ui = new GameObject("Tas Studio");
            UnityEngine.Object.DontDestroyOnLoad(_ui);
            _window = _ui.AddComponent<TasDesktopHost>();
            _window.Initialize(_session);
            _launcher = new TasLauncher(_session, () => _enabled && !_disablePending,
                () => _window.OpenDesktop(), () => _menuEntry.Open());
            EnableRuntime();
            _menuEntry = new TasMenuEntry(host, panel => panel.AddComponent<TasSettingsPanel>().Build(panel, _session, _launcher,
                () => _disablePending ? "Cancel disable" : _enabled ? "Disable Tas Studio" : "Enable Tas Studio", ToggleEnabled,
                () => _window.OpenDesktop(), () => _enabled && !_disablePending));
            host.Log("Tas Studio loaded; " + _patches.PatchedMethods + " runtime hooks installed. Open Mods > Tas Studio to create, load or replay a run. Configure shortcuts in Mods > Tas Studio > Keybinds.");
        }
        private void ToggleEnabled()
        {
            if (_disablePending) _disablePending = false;
            else if (_enabled) _disablePending = true;
            else EnableRuntime();
            _menuEntry?.Refresh();
        }
        private void EnableRuntime()
        {
            // Keep the session/movie while disabled, but remove every runtime
            // hook and loop callback. Only the Recharge menu subscription remains.
            try
            {
                _patches = new GamePatches(); _patches.Install(_session);
                _loop = new LoopHooks(Early, End, _session.SampleFrameInput);
                _enabled = true; _disablePending = false;
                _ui.SetActive(true);
            }
            catch { DisableRuntime(); throw; }
        }
        private void Early()
        {
            _profileAdvancing = _session.Active && !_session.Frozen &&
                (_session.Mode == SessionMode.Recording || _session.Mode == SessionMode.Playback);
            _session.Profiler.Begin(_profileAdvancing);
            using (_session.Profiler.Measure(ProfileSection.DesktopCommands)) _window?.PumpDesktop();
            _session.Early();
            if (!_disablePending) return;
            try
            {
                // Execute at the loop boundary, not inside a menu click. Stop
                // saves the run and retains guards through the full scene reload.
                if (_check.Running) _check.Cancel();
                if (_session.Active) _session.Stop();
            }
            catch (Exception error)
            {
                _disablePending = false;
                _host.LogError("Could not disable Tas Studio safely: " + error.Message);
                _menuEntry?.Refresh();
            }
        }
        private void End()
        {
            try
            {
            _session.End();
            _launcher?.Tick();
            _window?.RefreshPlayerStats();
            if (_disablePending)
            {
                if (!_session.Active) { DisableRuntime(); _menuEntry?.Refresh(); }
                return;
            }
            _check.Tick();
            _session.Audit.Tick();
            }
            finally
            {
                _session.Profiler.End(_session.LastFramePus);
                if (_session.Profiler.AutoSaveDue(Time.realtimeSinceStartupAsDouble,_profileAdvancing,_session.Frozen)) _session.SaveProfile();
            }
        }
        private void DisableRuntime()
        {
            try { _loop?.Dispose(); }
            finally
            {
                try { _patches?.Dispose(); }
                finally
                {
                    _loop = null; _patches = null;
                    _enabled = _disablePending = false;
                    if (_ui != null) _ui.SetActive(false);
                }
            }
        }
        private static Assembly ResolveDependency(object sender, ResolveEventArgs args)
        {
            if (new AssemblyName(args.Name).Name != "0Harmony") return null;
            var path = Path.Combine(Path.GetDirectoryName(typeof(TasMod).Assembly.Location), "0Harmony.dll");
            return File.Exists(path) ? Assembly.LoadFrom(path) : null;
        }
        public void OnUnload()
        {
            try
            {
                try { _menuEntry?.Dispose(); }
                finally { _session?.Dispose(); }
            }
            finally
            {
                try { DisableRuntime(); }
                finally
                {
                    if (_ui != null) UnityEngine.Object.Destroy(_ui);
                    AppDomain.CurrentDomain.AssemblyResolve -= ResolveDependency;
                    _session = null; _ui = null; _window = null; _launcher = null; _menuEntry = null; _check = null; _host = null;
                }
            }
        }
    }
}
