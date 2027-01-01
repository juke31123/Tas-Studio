using System;
using Igtap.Tas.Core;

namespace Igtap.Tas.Runtime
{
    // Settings-menu actions use the same frame-boundary queue as desktop commands.
    internal sealed class TasLauncher
    {
        private readonly TasSession _session;
        private readonly Func<bool> _enabled;
        private readonly Action _openDesktop, _openSettings;
        private SessionMode? _launchMode;
        private string _replayResult;
        public bool Busy { get; private set; }
        public string Error { get; private set; } = "";
        public bool CanLaunch => _enabled() && !Busy && !_launchMode.HasValue && !_session.Active && !_session.HasPendingEdits && _session.IsMainMenu;
        public TasLauncher(TasSession session, Func<bool> enabled, Action openDesktop, Action openSettings)
        { _session = session; _enabled = enabled; _openDesktop = openDesktop; _openSettings = openSettings; }
        private void Submit(Action action)
        {
            if (!CanLaunch) { Error = "Return to the main menu and enable Tas Studio before loading or starting a run."; return; }
            Busy = true; Error = "";
            if (!_session.TryQueue(() => {
                try { if (!_enabled()) throw new InvalidOperationException("Tas Studio is disabled."); action(); }
                catch (Exception e) { Error = e.Message; }
                finally { Busy = false; }
            })) { Busy = false; Error = "Another action is pending. Try again."; }
        }
        public void Load(string name) => Submit(() => _session.LoadNamed(name));
        public void Create(string name, TasStartSetup setup)
        {
            var selected = setup.Clone();
            Submit(() => {
                selected.Validate(); _session.FileName = MovieStore.NormalizeName(name);
                _session.StartPaused = true; _session.StartConfiguredRecording(selected); _launchMode = SessionMode.Recording;
            });
        }
        public void Replay() => Submit(() => {
            _session.StartPlayback();
            _replayResult = null;
            _launchMode = SessionMode.Playback;
        });
        public void ContinueEditing() => Submit(() => {
            _session.ContinueEditing();
            _launchMode = SessionMode.Recording;
        });
        public void Tick()
        {
            if (!_launchMode.HasValue) return;
            if (_launchMode == SessionMode.Playback)
            {
                TickMenuReplay();
                return;
            }
            if (_session.Frozen && _session.Mode == _launchMode.Value)
            {
                _launchMode = null;
                try { _openDesktop(); } catch (Exception e) { Error = "Could not open desktop controls: " + e.Message; }
            }
            else if (!_session.Active || _session.Mode == SessionMode.Desync || _session.Mode == SessionMode.Complete)
            { _launchMode = null; Error = _session.Status; }
        }
        private void TickMenuReplay()
        {
            // Only the settings button owns this round trip. A manual branch,
            // audit or Path finder preview takes over the transport.
            if (!_enabled() || _session.Mode == SessionMode.Recording || _session.Audit.Running ||
                _session.SearchPreview || _session.HasPendingEdits)
            { _launchMode = null; return; }
            if (_session.Mode == SessionMode.Complete || _session.Mode == SessionMode.Desync)
            {
                _replayResult = _session.Status;
                _session.TryQueue(_session.Stop);
                return;
            }
            if (_session.Active) return; // Wait for Stop's scene reload and save guards.
            _launchMode = null;
            if (!_session.IsMainMenu) { Error = _session.Status; return; }
            if (_replayResult != null) _session.ReportStatus(_replayResult);
            try { _openSettings(); }
            catch (Exception e) { Error = "Could not reopen Tas Studio settings. " + e.Message; }
        }
    }
}
