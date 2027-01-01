using System;
using System.Collections.Generic;
using Igtap.Tas.Core;
using Igtap.Tas.Runtime;
using Recharge.ModApi;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.InputSystem;
using UnityEngine.EventSystems;

namespace Igtap.Tas.UI
{
    // A real Recharge settings panel, parented to the game's menu canvas.
    internal sealed class TasSettingsPanel : MonoBehaviour
    {
        private TasSession _session;
        private TasLauncher _launcher;
        private Func<bool> _enabled;
        private Func<string> _toggleLabel;
        private TMP_FontAsset _font;
        private TMP_Text _status, _selected, _filePage;
        private TMP_InputField _name;
        private TMP_InputField _vmanSeconds;
        private TMP_Text _vmanDurationLabel;
        private GameObject _startDropdown;
        private string _mapChoicesKey;
        private bool _startDropdownOpen;
        private double _nextMapScan;
        private Button _toggle, _create, _load, _replay, _continueEditing, _start, _desktop, _omni, _dashCount;
        private readonly GameObject[] _pages = new GameObject[4];
        private readonly Button[] _bindingButtons = new Button[Keybinds.Titles.Length];
        private TMP_Text _shortcutHelp, _bindingHelp;
        private int _capture = -1;
        private readonly Button[] _fileButtons = new Button[5];
        private IReadOnlyList<MovieFile> _files = Array.Empty<MovieFile>();
        private readonly TasStartSetup _setup = new TasStartSetup();
        private int _fileOffset;
        private double _nextRefresh;
        private string _error = "";
        private RectTransform _panel;
        private Canvas _canvas;
        private bool _hasFrameRates;
        private float _maximumScale;
        private TasOptionHover _hovered;
        private RectTransform _tooltip;
        private TMP_Text _tooltipText;
        private Vector2 _hoverPosition;
        private double _showHelpAt;

        public void Build(GameObject panel, TasSession session, TasLauncher launcher, Func<string> toggleLabel,
            Action toggle, Action openDesktop, Func<bool> enabled)
        {
            _session = session; _launcher = launcher; _toggleLabel = toggleLabel; _enabled = enabled;
            _font = panel.GetComponentInChildren<TMP_Text>(true)?.font;
            PanelLayout.Apply(panel, new Vector2(850, 800));
            PauseMenuHelper.NormalizePanelLayout(panel, 365, -365);
            _panel = panel.GetComponent<RectTransform>();
            _panel.pivot = new Vector2(.5f, .5f);
            _canvas = panel.GetComponentInParent<Canvas>()?.rootCanvas;
            _maximumScale = Mathf.Min(Mathf.Abs(_panel.localScale.x), Mathf.Abs(_panel.localScale.y));
            for (int i = 0; i < _pages.Length; i++)
            {
                var page = new GameObject("TasPage" + i, typeof(RectTransform)); page.transform.SetParent(panel.transform, false);
                ((RectTransform)page.transform).sizeDelta = new Vector2(800, 660);
                PauseMenuHelper.IgnoreLayout(page); _pages[i] = page;
            }
            _status = Label(panel.transform, 0, -315, 770, 65, "");
            var home = _pages[0].transform;
            _selected = Label(home, 0, 282, 750, 65, "");
            Label(home, -195, 207, 370, 35, "TAS files");
            Label(home, 195, 207, 370, 35, "Use selected TAS");
            _create = Button(home, -195, 158, 370, "Create New TAS", () => ShowPage(1),
                "Choose a starting level or custom map, recording FPS, and starting abilities from the main menu.");
            _load = Button(home, -195, 101, 370, "Load TAS", () => { RefreshFiles(); ShowPage(2); },
                "Browse the saved TAS files in your Movies folder and select a run.");
            _replay = Button(home, 195, 158, 370, "Start Replay", _launcher.Replay,
                "Play the selected TAS at its recorded frame rate, then return here. Desktop editors stay closed.");
            _continueEditing = Button(home, 195, 101, 370, "Continue editing", _launcher.ContinueEditing,
                "Verify the selected TAS through its last frame, then open a paused recording you can extend.");
            Label(home, 0, 14, 750, 35, "Studio tools");
            _desktop = Button(home, -195, -34, 370, "Open desktop editors", openDesktop,
                "Open the Controls and Frame Editor windows alongside the game.");
            Button(home, 195, -34, 370, "Keybinds", () => ShowPage(3),
                "Change shortcuts for recording, playback, stepping, and opening desktop tools.");
            _toggle = Button(home, 0, -123, 370, "", toggle,
                "Toggle Tas Studio. You can turn it back on here in the Mods menu.");
            _shortcutHelp = Label(home, 0, -215, 750, 72, "");

            var keys = _pages[3].transform;
            Label(keys, 0, 290, 750, 40, "Tas Studio keybinds");
            for (int i = 0; i < _bindingButtons.Length; i++)
            {
                int action = i;
                Label(keys, -150, 220 - i * 50, 420, 42, Keybinds.Titles[i]);
                _bindingButtons[i] = Button(keys, 235, 220 - i * 50, 220, "", () => { _capture = action; },
                    "Change the shortcut for " + Keybinds.Titles[i] + ". Press Escape to cancel or Delete to clear the binding.");
            }
            _bindingHelp = Label(keys, 0, -155, 750, 80, "");
            Button(keys, -195, -235, 370, "Restore defaults", () => { _capture = -1; _session.SaveBindings(new Keybinds()); },
                "Reset all Tas Studio shortcuts to their default keys and save the changes.");
            Button(keys, 195, -235, 370, "Back", () => ShowPage(0));

            var create = _pages[1].transform;
            Label(create, 0, 324, 750, 36, "New TAS");
            Label(create, -280, 270, 180, 36, "TAS name");
            _name = PanelWidgets.CreateInputField(create, _font, new Vector2(80, 270), new Vector2(520, 38), "my-run");
            _name.text = session.FileName; _name.characterLimit = 60; PauseMenuHelper.IgnoreLayout(_name.gameObject);
            Help(_name.gameObject, "Filename for the new TAS. You can rename it later from the desktop Controls window.");
            Label(create, -280, 218, 180, 36, "Start position");
            Label(create, -195, 71, 370, 30, "Movement abilities");
            Label(create, 195, 71, 370, 30, "Map and character upgrades");
            Choice(create, -195, 28, "Wall jump", () => _setup.WallJump, v => _setup.WallJump = v, "Start with the ability to jump off walls.");
            Choice(create, -195, -17, "Extra air jump", () => _setup.DoubleJump, v => _setup.DoubleJump = v, "Start with one extra jump you can use while airborne.");
            Choice(create, -195, -62, "Dash", () => _setup.Dash, v => _setup.Dash = v, "Unlock dash at the start of this TAS. This also makes the dash count and Omni dash options available.");
            _omni = Choice(create, -195, -107, "Omnidirectional dash", () => _setup.OmniDash, v => _setup.OmniDash = v, "Allow vertical and diagonal dashes. Requires Dash.");
            _dashCount = Button(create, -195, -152, 370, "Air dashes: 1 of 2", () => {
                _setup.AirDashes = _setup.AirDashes == 1 ? 2 : 1;
                PauseMenuHelper.SetButtonLabel(_dashCount.gameObject, "Air dashes: " + _setup.AirDashes + " of 2");
            }, "Click to switch between one and two air dashes. Requires Dash.");
            Choice(create, 195, 28, "Block swap", () => _setup.BlockSwap, v => _setup.BlockSwap = v, "Enable dashes to swap which set of colored blocks is solid.");
            Choice(create, 195, -17, "Dash + air-jump refill orbs", () => _setup.RefillOrbs, v => _setup.RefillOrbs = v,
                "Activate refill orbs on the map. Touch one to refill its matching dash or extra air jump.");
            Choice(create, 195, -62, "Zipper platforms", () => _setup.Zippers, v => _setup.Zippers = v, "Activate moving zipper platforms that start when the player touches them.");
            Choice(create, 195, -107, "Player light", () => _setup.Light, v => _setup.Light = v, "Give the player a light at the start of the TAS.");
            var rates = GameFrameRates.Available();
            _hasFrameRates = rates.Length > 0;
            int selectedRate = Array.IndexOf(rates, Application.targetFrameRate);
            if (selectedRate < 0) selectedRate = 0;
            if (_hasFrameRates) _setup.FrameRate = rates[selectedRate];
            Label(create,-307,164,145,36,"Run mode");
            _vmanDurationLabel = Label(create, -287, 117, 175, 36, "VMAN duration");
            _vmanSeconds = PanelWidgets.CreateInputField(create, _font, new Vector2(-101, 117), new Vector2(165, 36), "Seconds");
            _vmanSeconds.text = "60"; _vmanSeconds.characterLimit = 5; PauseMenuHelper.IgnoreLayout(_vmanSeconds.gameObject);
            Help(_vmanSeconds.gameObject, "Duration of the timed VMAN run, in whole seconds.");
            Label(create, 98, 164, 170, 36, "Recording FPS");
            _start = Button(create, -195, -231, 370, "Start TAS", () => {
                var setup = _setup.Clone(); if (!setup.Dash) setup.OmniDash = false;
                if(setup.VmanMode==1){if(!int.TryParse(_vmanSeconds.text,out setup.VmanSeconds))throw new InvalidOperationException("Enter a VMAN duration in whole seconds.");}
                _launcher.Create(_name.text, setup);
            }, "Load the selected start and open the desktop editors in paused recording mode. Your game saves are preserved.");
            Button(create, 195, -231, 370, "Back", () => ShowPage(0));
            // Draw dropdowns above the ability and upgrade controls.
            Help(Dropdown(create, new Vector2(-112, 164), new Vector2(250, 36),
                new[] {"Normal", "Timed VMAN", "VMAN practice"}, 0, value => { _setup.VmanMode = value; RefreshState(); }),
                "Choose normal play, a timed VMAN run, or VMAN practice mode.");
            if (_hasFrameRates)
                Help(Dropdown(create, new Vector2(276, 164), new Vector2(190, 36),
                    Array.ConvertAll(rates, fps => fps.ToString()), selectedRate, value => _setup.FrameRate = rates[value]),
                    "Choose the input frame rate for recording and replay. Physics updates still run at 50 Hz.");
            else Label(create, 276, 164, 190, 36, "FPS unavailable");
            RefreshStartSelection();

            var files = _pages[2].transform;
            _filePage = Label(files, 0, 290, 740, 40, "");
            for (int i = 0; i < _fileButtons.Length; i++)
            {
                int slot = i;
                _fileButtons[i] = Button(files, 0, 220 - i * 65, 750, "", () => {
                    int index = _fileOffset + slot;
                    if (index < _files.Count) { _launcher.Load(_files[index].Name); ShowPage(0); }
                }, "Select this saved TAS. Then choose Start Replay or Continue editing from the previous page.");
            }
            Button(files, -260, -135, 230, "Previous", () => { _fileOffset = Math.Max(0, _fileOffset - 5); RefreshFileRows(); }, "Show the previous page of saved TAS files.");
            Button(files, 0, -135, 230, "Refresh", RefreshFiles, "Scan the Movies folder again for saved TAS files.");
            Button(files, 260, -135, 230, "Next", () => { if (_fileOffset + 5 < _files.Count) _fileOffset += 5; RefreshFileRows(); }, "Show the next page of saved TAS files.");
            Button(files, 0, -225, 500, "Back", () => ShowPage(0));
            BuildTooltip(panel.transform);
            ShowPage(0); RefreshState(); panel.SetActive(false);
        }
        private TMP_Text Label(Transform parent, float x, float y, float width, float height, string text)
        {
            var label = PanelWidgets.CreateLabel(parent, _font, new Vector2(x, y), new Vector2(width, height), text, fontSize: 17);
            label.textWrappingMode = TextWrappingModes.Normal; label.enableAutoSizing = true;
            label.fontSizeMin = 12; label.fontSizeMax = 17; label.overflowMode = TextOverflowModes.Ellipsis;
            PauseMenuHelper.IgnoreLayout(label.gameObject); return label;
        }
        private Button Button(Transform parent, float x, float y, float width, string label, Action action, string help = null)
        {
            var go = PanelWidgets.CreateButton(parent, _font, "Tas_" + label, new Vector2(x, y), new Vector2(width, 42), label, 18);
            PauseMenuHelper.IgnoreLayout(go);
            var text = go.GetComponentInChildren<TMP_Text>(true);
            if (text != null)
            {
                text.enableAutoSizing = true; text.fontSizeMin = 12; text.fontSizeMax = 18;
                text.textWrappingMode = TextWrappingModes.NoWrap; text.overflowMode = TextOverflowModes.Ellipsis;
            }
            if (help != null) Help(go, help);
            var button = go.GetComponent<Button>(); button.onClick.AddListener(() => {
                try { _error = ""; action(); } catch (Exception e) { _error = e.Message; }
                RefreshState();
            }); return button;
        }
        private Button Choice(Transform parent, float x, float y, string title, Func<bool> get, Action<bool> set, string help)
        {
            Button button = null;
            string Text() => (get() ? "[X] " : "[ ] ") + title;
            button = Button(parent, x, y, 370, Text(), () => { set(!get()); PauseMenuHelper.SetButtonLabel(button.gameObject, Text()); }, help);
            return button;
        }
        private void Help(GameObject control, string text) => control.AddComponent<TasOptionHover>().Bind(this, text);

        private GameObject Dropdown(Transform parent, Vector2 position, Vector2 size, string[] choices, int selected,
            Action<int> changed, Action<bool> opened = null)
        {
            TMP_Text[] rows = Array.Empty<TMP_Text>();
            var control = PanelWidgets.CreateDropdown(parent, _font, position, size, choices, selected, changed, open =>
            {
                if (open)
                    foreach (var label in rows)
                    {
                        // Recharge rows are shorter than their headers. With the
                        // game's font, TMP can ellipsize away the entire line.
                        label.ForceMeshUpdate();
                        if (label.textInfo.characterCount == 0)
                        {
                            label.overflowMode = TextOverflowModes.Truncate;
                            label.ForceMeshUpdate();
                        }
                    }
                opened?.Invoke(open);
            });
            var list = control.transform.Find("List");
            if (list != null)
            {
                var labels = new List<TMP_Text>();
                foreach (var button in list.GetComponentsInChildren<Button>(true))
                {
                    var label = button.GetComponentInChildren<TMP_Text>(true);
                    if (label == null) continue;
                    label.enableAutoSizing = true;
                    label.fontSizeMin = 8;
                    label.fontSizeMax = 15;
                    label.textWrappingMode = TextWrappingModes.NoWrap;
                    labels.Add(label);
                }
                rows = labels.ToArray();
            }
            return control;
        }

        private void BuildTooltip(Transform parent)
        {
            var bubble = new GameObject("TasOptionTooltip", typeof(RectTransform), typeof(Image));
            bubble.transform.SetParent(parent, false);
            PauseMenuHelper.IgnoreLayout(bubble);
            _tooltip = (RectTransform)bubble.transform;
            _tooltip.anchorMin = _tooltip.anchorMax = new Vector2(.5f, .5f);
            _tooltip.sizeDelta = new Vector2(460, 78);
            var image = bubble.GetComponent<Image>();
            image.color = new Color32(22, 27, 35, 250); image.raycastTarget = false;
            _tooltipText = Label(bubble.transform, 0, 0, 430, 64, "");
            _tooltipText.raycastTarget = false;
            _tooltipText.alignment = TextAlignmentOptions.MidlineLeft;
            bubble.SetActive(false);
        }

        internal void BeginHover(TasOptionHover option, PointerEventData pointer)
        {
            if (_tooltip == null || !RectTransformUtility.ScreenPointToLocalPointInRectangle(_panel, pointer.position, pointer.enterEventCamera, out _hoverPosition)) return;
            ClearHover();
            _hovered = option;
            _showHelpAt = Time.realtimeSinceStartupAsDouble + .45;
        }

        internal void EndHover(TasOptionHover option)
        {
            if (_hovered == option) ClearHover();
        }

        private void ClearHover()
        {
            _hovered = null;
            if (_tooltip != null) _tooltip.gameObject.SetActive(false);
        }

        private void UpdateTooltip()
        {
            if (_hovered == null || _tooltip.gameObject.activeSelf || Time.realtimeSinceStartupAsDouble < _showHelpAt) return;
            var bounds = _panel.rect;
            Vector2 half = _tooltip.sizeDelta * .5f;
            float left = Mathf.Clamp(_hoverPosition.x + 14, bounds.xMin + 8, bounds.xMax - 2 * half.x - 8);
            float y = _hoverPosition.y - half.y - 20;
            if (y - half.y < bounds.yMin + 8) y = _hoverPosition.y + half.y + 20;
            _tooltip.anchoredPosition = new Vector2(left + half.x, Mathf.Clamp(y, bounds.yMin + half.y + 8, bounds.yMax - half.y - 8));
            _tooltipText.text = _hovered.Text;
            _tooltip.SetAsLastSibling();
            _tooltip.gameObject.SetActive(true);
        }

        private void OnEnable() { if (_session != null) { _session.SuppressHotkeys = true; ShowPage(0); RefreshState(); } }
        private void OnDisable() { _capture = -1; ClearHover(); if (_session != null) _session.SuppressHotkeys = false; }
        private void LateUpdate()
        {
            if (_panel == null || _canvas == null || !(_panel.parent is RectTransform parent)) return;
            // CanvasScaler and ancestor transforms change the actual on-screen size.
            // Convert the visible viewport into parent units rather than treating pixels
            // as UI units. Apply after canvas updates and repeat when the window resizes.
            var camera = _canvas.renderMode == RenderMode.ScreenSpaceOverlay ? null : _canvas.worldCamera;
            var viewport = Screen.safeArea;
            if (camera != null)
            {
                var pixels = camera.pixelRect;
                viewport = Rect.MinMaxRect(Mathf.Max(viewport.xMin, pixels.xMin), Mathf.Max(viewport.yMin, pixels.yMin),
                    Mathf.Min(viewport.xMax, pixels.xMax), Mathf.Min(viewport.yMax, pixels.yMax));
            }
            if (viewport.width <= 0 || viewport.height <= 0 || _panel.rect.width <= 0 || _panel.rect.height <= 0) return;
            if (!RectTransformUtility.ScreenPointToLocalPointInRectangle(parent, viewport.min, camera, out var minimum) ||
                !RectTransformUtility.ScreenPointToLocalPointInRectangle(parent, viewport.max, camera, out var maximum)) return;
            float scale = Mathf.Min(_maximumScale, Mathf.Min(Mathf.Abs(maximum.x - minimum.x) * .9f / _panel.rect.width,
                Mathf.Abs(maximum.y - minimum.y) * .88f / _panel.rect.height));
            if (scale <= 0) return;
            var desiredScale = new Vector3(scale, scale, _panel.localScale.z);
            var center = (minimum + maximum) * .5f;
            var desiredPosition = new Vector3(center.x, center.y, _panel.localPosition.z);
            if ((_panel.localScale - desiredScale).sqrMagnitude > .000001f) _panel.localScale = desiredScale;
            if ((_panel.localPosition - desiredPosition).sqrMagnitude > .000001f) _panel.localPosition = desiredPosition;
        }
        private void Update()
        {
            UpdateTooltip();
            if (_session != null) _session.SuppressHotkeys = true;
            CaptureBinding();
            if (_session == null || Time.realtimeSinceStartupAsDouble < _nextRefresh) return;
            _nextRefresh = Time.realtimeSinceStartupAsDouble + .2; RefreshState();
            if(_pages[1].activeSelf&&!_startDropdownOpen&&Time.realtimeSinceStartupAsDouble>=_nextMapScan)
            {_nextMapScan=Time.realtimeSinceStartupAsDouble+1;RefreshStartSelection();}
        }
        private void ShowPage(int page)
        { _capture = -1; ClearHover(); if(page==1)RefreshStartSelection(true); for (int i = 0; i < _pages.Length; i++) _pages[i].SetActive(i == page); }
        private void RefreshStartSelection(bool force=false)
        {
            var maps=CustomMaps.Available();
            string key=string.Join("\n",Array.ConvertAll(maps,m=>m.Id+"\t"+m.Name));
            if(!force&&key==_mapChoicesKey)return;
            _mapChoicesKey=key;_startDropdownOpen=false;
            if(_startDropdown!=null){_startDropdown.SetActive(false);UnityEngine.Object.Destroy(_startDropdown);}
            var starts=new string[_setup.CourseCount+1+maps.Length];starts[0]="New game - Area 1";
            for(int i=1;i<=_setup.CourseCount;i++)starts[i]="Level "+i+" - Area "+(i<=5?"1":"2")+(i>=11?" (overgrown)":"");
            int selected=_setup.Course;
            for(int i=0;i<maps.Length;i++){starts[_setup.CourseCount+1+i]="Custom: "+maps[i].Name;if(maps[i].Id==_setup.CustomMapId)selected=_setup.CourseCount+1+i;}
            if(_setup.IsCustomMap&&selected<=_setup.CourseCount){_setup.CustomMapId=_setup.CustomMapName=_setup.CustomMapHash="";_setup.Course=0;selected=0;}
            _startDropdown=Dropdown(_pages[1].transform,new Vector2(80,218),new Vector2(520,38),starts,selected,value=>{
                bool custom=value>_setup.CourseCount;_setup.Course=custom?0:value;
                _setup.CustomMapId=custom?maps[value-_setup.CourseCount-1].Id:"";_setup.CustomMapName=custom?maps[value-_setup.CourseCount-1].Name:"";_setup.CustomMapHash="";
            },open=>_startDropdownOpen=open);
            Help(_startDropdown, "Choose New game, a level, or an installed custom map. Levels 11–15 use overgrown layouts. Custom maps use their main spawn.");
        }
        private void CaptureBinding()
        {
            var keyboard = Keyboard.current;
            if (_capture < 0 || keyboard == null) return;
            foreach (var key in keyboard.allKeys)
            {
                if (!key.wasPressedThisFrame) continue;
                if (key.keyCode == Key.Escape) { _capture = -1; _error = ""; RefreshState(); return; }
                try
                {
                    if (TasHotkeys.Modified(keyboard)) throw new ArgumentException("Choose a single key without Ctrl, Shift, Alt or Windows.");
                    var bindings = _session.Bindings.Copy();
                    bindings.Assign((TasShortcut)_capture, key.keyCode == Key.Delete ? "" : key.keyCode.ToString());
                    _session.SaveBindings(bindings); _capture = -1; _error = "";
                }
                catch (Exception e) { _error = e.Message; }
                RefreshState(); return;
            }
        }
        private void RefreshFiles()
        {
            _files = _session.Store.ListMovies();
            _fileOffset = Math.Min(_fileOffset, Math.Max(0, (_files.Count - 1) / 5 * 5)); RefreshFileRows();
        }
        private void RefreshFileRows()
        {
            _filePage.text = _files.Count == 0 ? "No saved .tas.json runs found." : "Saved runs " + (_fileOffset + 1) + "-" + Math.Min(_fileOffset + 5, _files.Count) + " / " + _files.Count;
            for (int i = 0; i < _fileButtons.Length; i++)
            {
                bool exists = _fileOffset + i < _files.Count;
                _fileButtons[i].gameObject.SetActive(exists);
                if (exists) PauseMenuHelper.SetButtonLabel(_fileButtons[i].gameObject, "Load: " + _files[_fileOffset + i].Name);
            }
        }
        private void RefreshState()
        {
            if (_status == null || _toggle == null) return;
            var bindings = _session.Bindings;
            PauseMenuHelper.SetButtonLabel(_desktop.gameObject, "Desktop editors (" + bindings.Label(TasShortcut.Editors) + ")");
            _shortcutHelp.text = "Create, load, or replay a TAS from the main menu.\n" +
                bindings.Label(TasShortcut.Pause) + " pause / resume  ·  " + bindings.Label(TasShortcut.Step) + " step frame  ·  " +
                bindings.Label(TasShortcut.StepPu) + " step physics";
            for (int i = 0; i < _bindingButtons.Length; i++)
                PauseMenuHelper.SetButtonLabel(_bindingButtons[i].gameObject, _capture == i ? "Press a key..." : bindings.Label((TasShortcut)i));
            _bindingHelp.text = _capture >= 0 ? "Press F1-F12, A-Z or 0-9. Escape cancels; Delete clears.\n" + Keybinds.Titles[_capture] :
                "Click a binding to change it. Changes save automatically.\nShortcuts work in the game and desktop editors.\nAvoid keys used for game actions. Ctrl+S and editor keys stay unchanged.";
            _selected.text = "Selected: " + _session.FileName + "  |  " + _session.Movie.Frames.Count + " frames\nLoaded: "+_session.Adapter.LoadedMapLabel;
            _create.interactable = _load.interactable = _start.interactable = _launcher.CanLaunch;
            _start.interactable &= _hasFrameRates;
            _replay.interactable = _continueEditing.interactable = _launcher.CanLaunch && _session.Movie.Frames.Count > 0;
            _desktop.interactable = _enabled();
            _omni.interactable = _dashCount.interactable = _setup.Dash;
            bool timed = _setup.VmanMode == 1;
            _vmanSeconds.interactable = timed;
            _vmanSeconds.gameObject.SetActive(timed);
            _vmanDurationLabel.gameObject.SetActive(timed);
            if (!_setup.Dash) { _setup.OmniDash = false; PauseMenuHelper.SetButtonLabel(_omni.gameObject, "[ ] Omnidirectional dash"); }
            foreach (var button in _fileButtons) if (button != null) button.interactable = _launcher.CanLaunch;
            PauseMenuHelper.SetButtonLabel(_toggle.gameObject, _toggleLabel());
            _status.text = _error.Length > 0 ? _error : _session.KeybindError.Length > 0 ? _session.KeybindError : _launcher.Error.Length > 0 ? _launcher.Error : _session.Status;
        }
    }

    internal sealed class TasOptionHover : MonoBehaviour, IPointerEnterHandler, IPointerExitHandler
    {
        private TasSettingsPanel _panel;
        internal string Text { get; private set; }
        internal void Bind(TasSettingsPanel panel, string text) { _panel = panel; Text = text; }
        public void OnPointerEnter(PointerEventData pointer) { if (_panel != null) _panel.BeginHover(this, pointer); }
        public void OnPointerExit(PointerEventData pointer) { if (_panel != null) _panel.EndHover(this); }
        private void OnDisable() { if (_panel != null) _panel.EndHover(this); }
    }
}
