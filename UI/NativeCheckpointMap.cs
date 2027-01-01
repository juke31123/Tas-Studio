using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Igtap.Tas.Core;
using Igtap.Tas.Core.Search;
using Igtap.Tas.DesktopModel;
using N = Igtap.Tas.UI.NativeMethods;

namespace Igtap.Tas.UI
{
    // A detached map of captured collider outlines. Only queued commands reach
    // Unity; drawing and editing this window never move the player or camera.
    internal sealed class NativeCheckpointMap : IDisposable
    {
        private readonly StudioChannel _channel;
        private readonly IntPtr _owner;
        private readonly bool _visible;
        private readonly Action<string, int> _improve;
        private readonly Action<SearchRoutePreview[], int> _selectRoute;
        private readonly Action<string> _timerChanged;
        private readonly Action<bool> _crossingsChanged;
        private readonly N.WindowProc _procedure;
        private N.WindowSizeState _windowSize;
        private readonly NativeTheme _theme = new NativeTheme();
        private NativeTooltips _tooltips;
        private readonly Dictionary<int,IntPtr> _controls=new Dictionary<int,IntPtr>();
        private IntPtr _handle;
        private string _className, _signature="", _error="";
        private float _scale=1;
        private double _centerX,_centerY,_zoom=1;
        private int _revision=-1,_selected=-1,_panX,_panY;
        private int _pendingSequence;
        private bool _panning;
        private string _windowTitle="",_requestedMapKey;
        private SearchCheckpoint[] _dragPoints;
        private SearchRoutePreview[] _routes = Array.Empty<SearchRoutePreview>();
        private int _selectedRoute = -1;
        private RouteTimeline _recorded = RouteTimeline.Empty;
        private SearchRoutePreview _selectedPreview;
        private MotionVector[] _prediction = Array.Empty<MotionVector>();
        private int _cursor, _join, _last, _first;
        private bool _markers, _fitAfterLoad, _pickLevel, _fitLevel, _unlinkLabel;
        private LevelPair[] _choices = Array.Empty<LevelPair>();
        private string _notice = "";
        private string _dragSignature;
        private int _dragIndex=-1,_dragX,_dragY;
        private double _dragOffsetX,_dragOffsetY;
        private bool _dragMoved;
        private bool _zoneMode, _zoneDrawing, _geometryVisible;
        private int _selectedZone = -1;
        private MotionVector _zoneAnchor;
        private ForbiddenZone? _zonePreview;
        private ForbiddenZone[] _zonesAtDrag, _shownZones = Array.Empty<ForbiddenZone>();
        private IntPtr _zoneHatch;
        private N.Rect _map;
        internal IntPtr Handle=>_handle;
        public NativeCheckpointMap(StudioChannel channel,IntPtr owner,bool visible, Action<string, int> improve,
            Action<SearchRoutePreview[], int> selectRoute = null, Action<string> timerChanged = null, Action<bool> crossingsChanged = null)
        { _channel=channel;_owner=owner;_visible=visible;_improve=improve;_selectRoute=selectRoute;_timerChanged=timerChanged;_crossingsChanged=crossingsChanged;_procedure=Procedure; }

        internal void SetAvoidCrossings(bool enabled)
        {
            if (_handle != IntPtr.Zero && _controls.TryGetValue(34, out var toggle))
                N.SendMessage(toggle, 0xF1, new IntPtr(enabled ? 1 : 0), IntPtr.Zero);
        }

        internal void SetTimer(string value)
        {
            if (_handle != IntPtr.Zero && _controls.ContainsKey(27) && Text(27) != value)
                N.SetWindowText(_controls[27], value);
        }

        internal void SelectRoute(SearchRoutePreview[] routes, int index)
        {
            if (_handle == IntPtr.Zero || _routes == null || !ReferenceEquals(routes, _routes) ||
                index < 0 || index >= _routes.Length || index == _selectedRoute) return;
            _selectedRoute = index;
            N.SendMessage(_controls[21], 0x186, new IntPtr(index), IntPtr.Zero);
            Refresh();
            N.InvalidateRect(_handle, IntPtr.Zero, false);
        }
        public void Open()
        {
            if(_handle!=IntPtr.Zero){if(_visible){N.ShowWindow(_handle,9);N.SetForegroundWindow(_handle);}return;}
            _windowTitle="";
            if(_className==null)
            {
                _className="TasStudio.Checkpoints."+Guid.NewGuid().ToString("N");
                var wc=new N.WindowClass{Size=(uint)Marshal.SizeOf<N.WindowClass>(),Style=N.RedrawOnResize,Instance=N.GetModuleHandle(null),
                    Procedure=Marshal.GetFunctionPointerForDelegate(_procedure),Cursor=N.LoadCursor(IntPtr.Zero,new IntPtr(32512)),
                    Background=_theme.Brush(NativeTheme.Back),Name=_className};
                if(N.RegisterClassEx(ref wc)==0)throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            _handle=N.CreateWindowEx(0,_className,"Tas Studio - Checkpoint map",0x02CF0000,
                _visible?unchecked((int)0x80000000):-30000,_visible?unchecked((int)0x80000000):-30000,1120,750,
                _owner,IntPtr.Zero,N.GetModuleHandle(null),IntPtr.Zero);
            if(_handle==IntPtr.Zero)throw new Win32Exception(Marshal.GetLastWin32Error());
            _scale=Math.Max(1,N.GetDpiForWindow(_handle)/96f);_theme.Scale(_scale);NativeTheme.DarkTitle(_handle);
            _theme.WindowIcon(_handle);
            Add(1,"BUTTON","Refresh map");Add(2,"BUTTON","Fit goals");Add(3,"BUTTON","Center player");Add(23,"BUTTON","Improve Run");
            Add(4,"STATIC","");
            Add(5,"LISTBOX","");Add(6,"STATIC","X");Add(7,"EDIT","0");Add(8,"STATIC","Y");Add(9,"EDIT","0");
            Add(10,"STATIC","Radius");Add(11,"EDIT","24");Add(12,"BUTTON","Apply point");
            Add(13,"BUTTON","Move up");Add(14,"BUTTON","Move down");Add(15,"BUTTON","Delete point");
            Add(16,"BUTTON","Clear route");Add(17,"BUTTON","Add current player");
            Add(19,"STATIC","");
            Add(20,"STATIC","Predicted routes");Add(21,"LISTBOX","");Add(22,"STATIC","Checkpoint order and finish");
            Add(24, "BUTTON", "Draw forbidden zones");
            Add(25, "BUTTON", "Delete zone");
            Add(26, "STATIC", "Improve (s)"); Add(27, "EDIT", "30");
            Add(28, "BUTTON", "Save map..."); Add(29, "BUTTON", "Load map...");
            Add(30, "BUTTON", "Jump / clip markers"); Add(31, "BUTTON", "Fit full path");
            if (!NativeTooltips.InitializeBars()) throw new Win32Exception(Marshal.GetLastWin32Error());
            Add(32, "msctls_trackbar32", "");
            Add(33, "STATIC", "");
            Add(34, "BUTTON", "Avoid crossings", check: true);
            Add(35, "BUTTON", "Level start");
            _tooltips = new NativeTooltips(_handle, _controls,
                (1, "Recapture collider outlines in the current game world. Useful after a map or level change."),
                (2, "Fit the player, checkpoints, and selected candidate route into view."),
                (3, "Center the map on the player without changing the route."),
                (5, "Select a checkpoint to edit it. In Level start mode, choose a level from this list or click its gold marker."),
                (7, "Horizontal world coordinate of the selected checkpoint."),
                (9, "Vertical world coordinate of the selected checkpoint."),
                (11, "Distance from the center that counts as hitting the checkpoint, in world units."),
                (12, "Apply the coordinates and radius to the selected checkpoint."),
                (13, "Visit this checkpoint one place earlier in the route."),
                (14, "Visit this checkpoint one place later in the route."),
                (15, "Remove this checkpoint. On a level start or finish, unlink both triggers and keep the intermediate points."),
                (35, "Show selectable level starts. Click a start to pin its matching finish. Existing checkpoints stay between them. Click this button again to cancel."),
                (16, "Clear the checkpoint list for this search."),
                (17, "Place a checkpoint at the player's current world position."),
                (21, "Preview a route on the map. A winning route appears first, followed by partial routes ranked by checkpoints reached and distance to the next point."),
                (23, "Improve the highlighted candidate using the independent Improve timer. Change the seconds between passes."),
                (27, "Total seconds for the next improvement pass. Shared with Results. Regular search and per-checkpoint budgets stay unchanged."),
                (34, NativePathFinderWindow.CrossingHelp),
                (28, "Save this map's ordered checkpoints, radii, finish and forbidden zones as a .tasmap file."),
                (29, "Replace the layout with a saved one for this course or custom map revision. The TAS inputs and search limits stay unchanged."),
                (30, "Show takeoffs in yellow and likely wallclips in pink. A clip needs an airborne turn into a wall followed by a jump."),
                (31, "Fit the entire recorded path and the selected prediction. Fit goals returns to the search section."),
                (32, "Drag through the recorded TAS and the selected prediction. Left and right step one frame. This does not move the game or edit inputs."),
                (24, "Toggle forbidden zone editing. Drag a rectangle to add a zone. Drag a red zone to move it. Searches reject the player position crossing any marked zone."),
                (25, "Remove the selected forbidden zone."));
            if(View!=null && !LevelPair.Linked(Points))N.SetWindowText(_controls[11],View.Options.GoalRadius.ToString("R",CultureInfo.InvariantCulture));
            Fonts();
            _signature="";_revision=-1;_requestedMapKey=null;_routes=null;_zoneMode=false;_selectedZone=-1;
            _shownZones=Array.Empty<ForbiddenZone>();_selectedPreview=null;_recorded=null;_notice="";_fitAfterLoad=false;
            _pickLevel = _fitLevel = _unlinkLabel = false;
            Layout();Refresh();
            if(_visible)N.ShowWindow(_handle,5);
        }
        private void Add(int id,string kind,string text, bool check = false)
        {
            uint style=kind=="LISTBOX"?0x00A00001u:kind=="EDIT"?0x00800080u:kind=="BUTTON"?(check?3u:11u):kind=="msctls_trackbar32"?16u:0;
            var h=N.CreateWindowEx(0,kind,text,0x50010000|style,0,0,1,1,_handle,new IntPtr(id),N.GetModuleHandle(null),IntPtr.Zero);
            if(h==IntPtr.Zero)throw new Win32Exception(Marshal.GetLastWin32Error());_controls[id]=h;
            if(check)N.SetWindowTheme(h, "", "");
            if(kind=="EDIT")N.SendMessage(h,0xC5,new IntPtr(32),IntPtr.Zero);
        }
        private void Fonts()
        {
            _theme.Scale(_scale);
            _tooltips?.Scale(_scale);
            foreach (var control in _controls.Values) N.SendMessage(control, 0x30, _theme.Normal, IntPtr.Zero);
        }
        private void Layout()
        {
            if(_handle==IntPtr.Zero||_controls.Count==0)return;
            N.GetClientRect(_handle,out var r);
            if (r.Right <= 0 || r.Bottom <= 0) return;
            int w=(int)(r.Right/_scale),h=(int)(r.Bottom/_scale),side=w-292;
            var moves = new List<(IntPtr Window, int X, int Y, int Width, int Height, uint Visibility)>(_controls.Count);
            void Move(int id, int x, int y, int width, int height) => moves.Add((_controls[id],
                (int)(x * _scale), (int)(y * _scale), (int)(width * _scale), (int)(height * _scale), 0));
            _map=new N.Rect{Left=(int)(16*_scale),Top=(int)(92*_scale),Right=(int)((side-16)*_scale),Bottom=(int)((h-100)*_scale)};
            Move(1,16,14,112,30);Move(2,134,14,92,30);Move(3,232,14,124,30);Move(31,362,14,114,30);
            Move(35,482,14,98,30);
            Move(28,side,14,132,30);Move(29,side+144,14,132,30);
            Move(30,16,52,154,30); Move(26,180,57,82,25); Move(27,264,52,60,30);
            Move(34,334,52,138,30); Move(23,476,52,104,30);
            Move(4,16,h-94,side-32,20);
            Move(32,16,h-72,side-32,28);Move(33,side,h-86,276,40);
            Move(24, side, 52, 164, 30); Move(25, side + 174, 52, 102, 30);
            int listSpace=Math.Max(136,h-396), pointHeight=(listSpace-50)/2;
            Move(22,side,92,276,22);Move(5,side,115,276,pointHeight);
            Move(20,side,120+pointHeight,276,22);Move(21,side,143+pointHeight,276,listSpace-pointHeight-51);
            int y=h-292;Move(6,side,y,24,26);Move(7,side+28,y,104,28);Move(8,side+144,y,24,26);Move(9,side+172,y,104,28);
            Move(10,side,y+40,72,26);Move(11,side+76,y+38,74,28);Move(12,side+158,y+38,118,30);
            Move(13,side,y+80,132,30);Move(14,side+144,y+80,132,30);
            Move(15,side,y+120,132,30);Move(16,side+144,y+120,132,30);
            Move(17,side,y+162,276,32);Move(19,16,h-42,w-32,36);
            N.PositionChildren(moves);
            N.RepaintLayout(_handle);
        }
        private SearchView View=>_channel.Latest?.Search;
        private bool Pending=>(_channel.Latest?.CompletedSequence??0)<_pendingSequence;
        private SearchCheckpoint[] Points=>View?.Options.Checkpoints??Array.Empty<SearchCheckpoint>();
        private SearchCheckpoint[] DrawPoints=>_dragPoints??Points;
        private ForbiddenZone[] Zones => View?.Options.ForbiddenZones ?? Array.Empty<ForbiddenZone>();
        private bool Editable => View != null && !View.Busy && !View.Preview && !Pending;
        internal static bool ShowsGeometry(Snapshot snapshot) =>
            snapshot?.Search is SearchView view && view.MapRevision > 0 &&
            (view.CapturedMapKey == snapshot.LoadedMapKey || view.ReconstructingMap);
        private SearchRoutePreview SelectedRoute => _routes != null && _selectedRoute >= 0 && _selectedRoute < _routes.Length ? _routes[_selectedRoute] : null;
        private bool CanImprove => View?.CanStart == true && !View.Busy && !View.Preview && !Pending && View.Result.Finished &&
            SelectedRoute is SearchRoutePreview route && (route.Winner ? View.Result.Inputs.Length > 0 : route.Inputs?.Length > 0);
        private string Text(int id){var b=new StringBuilder(512);N.GetWindowText(_controls[id],b,b.Capacity);return b.ToString();}
        private float Number(int id)
        { if(!float.TryParse(Text(id).Replace(',','.'),NumberStyles.Float,CultureInfo.InvariantCulture,out var v)||!Movie.Finite(v))throw new ArgumentException("Enter finite coordinates and a radius from 1 to 1000.");return v; }
        private void Send(Command c)
        {
            if(Pending)throw new InvalidOperationException("Wait for the previous map edit to apply.");
            if(!_channel.Send(c))throw new InvalidOperationException("The Studio command queue is unavailable.");
            if(c.Action=="searchCheckpoints"||c.Action=="searchCheckpointPlayer"||c.Action=="searchForbiddenZones"||c.Action=="searchLoadMap")_pendingSequence=c.Sequence;
            _notice="";
            _error="";
        }
        private void Save(List<SearchCheckpoint> points,int selected)
        {
            if(View==null||View.Busy||View.Preview||Pending)throw new InvalidOperationException("Wait for the current search or checkpoint edit to finish.");
            if(points.Count>64)throw new ArgumentException("Use at most 64 checkpoints.");
            foreach(var p in points)p.Validate();
            LevelPair.ValidateRoute(points.ToArray());
            _selected=selected;var options=View.Options.Copy();options.Checkpoints=points.ToArray();
            Send(new Command{Action="searchCheckpoints",SearchOptions=options});
        }
        private void SelectPoint()
        {
            if(_selected<0||_selected>=Points.Length)return;
            var p=Points[_selected];N.SetWindowText(_controls[7],p.X.ToString("R",CultureInfo.InvariantCulture));
            N.SetWindowText(_controls[9],p.Y.ToString("R",CultureInfo.InvariantCulture));
            // A gate's steering radius is unrelated to the author's next manual point.
            if (p.Gate == null) N.SetWindowText(_controls[11],p.Radius.ToString("R",CultureInfo.InvariantCulture));
        }
        private void Click(int id)
        {
            if (id == 28 || id == 29) { LayoutFile(id == 28); return; }
            if (id == 30)
            {
                _markers = !_markers;
                N.InvalidateRect(_controls[30], IntPtr.Zero, false);
                UpdateCursor(_cursor);
                return;
            }
            if (id == 31) { Fit(true); return; }
            if (id == 35 && Editable && _geometryVisible)
            {
                EndInteraction();
                _pickLevel = !_pickLevel && View.Levels.Length > 0;
                if (_pickLevel)
                {
                    var player = View.Player;
                    _choices = View.Levels.OrderBy(pair => Math.Pow(pair.Start.X-player.X,2) + Math.Pow(pair.Start.Y-player.Y,2)).ToArray();
                }
                _zoneMode = false;
                _error = "";
                _notice = View.Levels.Length == 0 ? "No active level with a matching start and finish was found. Try Refresh map." : "";
                N.InvalidateRect(_controls[24], IntPtr.Zero, false);
                N.InvalidateRect(_controls[35], IntPtr.Zero, false);
                Fit();
                Refresh();
                return;
            }
            if (id == 34) { _crossingsChanged?.Invoke(N.SendMessage(_controls[34], 0xF0, IntPtr.Zero, IntPtr.Zero).ToInt32() == 1); return; }
            if (id == 24)
            {
                EndInteraction();
                _zoneMode = !_zoneMode;
                _pickLevel = false;
                N.InvalidateRect(_controls[35], IntPtr.Zero, false);
                N.InvalidateRect(_controls[24], IntPtr.Zero, false);
                Refresh();
                return;
            }
            if (id == 25)
            {
                if (Editable && _zoneMode && _selectedZone >= 0 && _selectedZone < Zones.Length)
                {
                    var zones = new List<ForbiddenZone>(Zones);
                    zones.RemoveAt(_selectedZone);
                    SaveZones(zones, -1);
                }
                return;
            }
            var points=new List<SearchCheckpoint>(Array.ConvertAll(Points,p=>p.Copy()));
            bool selected=_selected>=0&&_selected<points.Count;
            bool pinned = selected && points[_selected].Gate != null;
            switch(id)
            {
                case 23:
                    if (CanImprove) { _improve(View.Result.JobId, _selectedRoute); _error = ""; }
                    break;
                case 1:Send(new Command{Action="searchMap"});break;
                case 2:Fit();break;
                case 3:if(View!=null){_centerX=View.Player.X;_centerY=View.Player.Y;}break;
                case 12:if(selected && !pinned){points[_selected]=new SearchCheckpoint{X=Number(7),Y=Number(9),Radius=Number(11)};Save(points,_selected);}break;
                case 13:case 14:
                    int next=_selected+(id==13?-1:1);
                    if(selected&&!pinned&&next>=0&&next<points.Count&&points[next].Gate==null){var p=points[_selected];points[_selected]=points[next];points[next]=p;Save(points,next);}break;
                case 15:
                    if (pinned) Save(LevelPair.Select(Points, null), 0);
                    else if(selected){points.RemoveAt(_selected);Save(points,Math.Min(_selected,points.Count-1));}
                    break;
                case 16:Save(new List<SearchCheckpoint>(),-1);break;
                case 17:Send(new Command{Action="searchCheckpointPlayer",Value=Number(11)});break;
            }
            N.InvalidateRect(_handle,IntPtr.Zero,false);
        }
        private double WorldX(int x)=>_centerX+(x-(_map.Left+_map.Right)*.5)/_zoom;
        private double WorldY(int y)=>_centerY-(y-(_map.Top+_map.Bottom)*.5)/_zoom;
        private int ScreenX(double x)=>(int)Math.Max(-100000,Math.Min(100000,(_map.Left+_map.Right)*.5+(x-_centerX)*_zoom));
        private int ScreenY(double y)=>(int)Math.Max(-100000,Math.Min(100000,(_map.Top+_map.Bottom)*.5-(y-_centerY)*_zoom));
        private bool InMap(int x,int y)=>x>=_map.Left&&x<_map.Right&&y>=_map.Top&&y<_map.Bottom;
        public bool ProcessKey(ref N.Message message)
        {
            if(message.Hwnd!=_handle||message.Id!=0x100||message.WParam.ToUInt64()!=27||(_dragIndex<0&&!_panning&&!_zoneDrawing))return false;
            EndInteraction();return true;
        }
        private void EndInteraction()
        {
            _dragPoints=null;_dragIndex=-1;_dragMoved=false;_panning=false;
            _zoneDrawing = false; _zonePreview = null; _zonesAtDrag = null;
            if(N.GetCapture()==_handle)N.ReleaseCapture();
            if(_handle!=IntPtr.Zero)N.InvalidateRect(_handle,IntPtr.Zero,false);
        }
        private void Link(LevelPair pair)
        {
            if (!Editable || !_pickLevel || !_geometryVisible) return;
            Save(LevelPair.Select(Points, pair), 0);
            _pickLevel = false;
            _fitLevel = true;
            N.InvalidateRect(_controls[35], IntPtr.Zero, false);
        }
        private void BeginPoint(int x,int y)
        {
            if(View==null||View.Busy||View.Preview||Pending)throw new InvalidOperationException("Wait for the current search or checkpoint edit to finish.");
            if (_pickLevel)
            {
                var pair = View.Levels.Where(p => GateHit(p.Start, x, y))
                    .OrderBy(p => Math.Abs(ScreenX(p.Start.X)-x) + Math.Abs(ScreenY(p.Start.Y)-y)).FirstOrDefault();
                if (pair != null) Link(pair);
                return;
            }
            int hit=-1;double closest=double.MaxValue;
            for(int i=0;i<Points.Length;i++)
            {
                double dx=x-ScreenX(Points[i].X),dy=y-ScreenY(Points[i].Y),distance=dx*dx+dy*dy;
                double radius=Math.Max(18*_scale,Math.Min(36*_scale,Points[i].Radius*_zoom));
                if((Points[i].Gate == null ? distance<=radius*radius : GateHit(Points[i], x, y))&&distance<closest){hit=i;closest=distance;}
            }
            if(hit<0)
            {
                var list=new List<SearchCheckpoint>(Array.ConvertAll(Points,p=>p.Copy()));
                int index = LevelPair.InsertIndex(list);
                list.Insert(index,new SearchCheckpoint{X=(float)WorldX(x),Y=(float)WorldY(y),Radius=Number(11)});Save(list,index);return;
            }
            _selected=hit;N.SendMessage(_controls[5],0x186,new IntPtr(hit),IntPtr.Zero);SelectPoint();
            if (Points[hit].Gate != null) { Refresh(); N.InvalidateRect(_handle,ref _map,false); return; }
            _dragIndex=hit;_dragPoints=Array.ConvertAll(Points,p=>p.Copy());_dragSignature=SearchFiles.Hash(Points);
            _dragX=x;_dragY=y;_dragMoved=false;_dragOffsetX=Points[hit].X-WorldX(x);_dragOffsetY=Points[hit].Y-WorldY(y);
            N.SetFocus(_handle);N.SetCapture(_handle);N.InvalidateRect(_handle,IntPtr.Zero,false);
        }
        private void MovePoint(int x,int y)
        {
            if(_dragIndex<0)return;
            if(Math.Abs(x-_dragX)+Math.Abs(y-_dragY)>=3*_scale)_dragMoved=true;
            if(!_dragMoved)return;
            _dragPoints[_dragIndex].X=(float)(WorldX(x)+_dragOffsetX);_dragPoints[_dragIndex].Y=(float)(WorldY(y)+_dragOffsetY);
            N.InvalidateRect(_handle,IntPtr.Zero,false);
        }
        private void DropPoint(int x,int y)
        {
            if(_dragIndex<0)return;MovePoint(x,y);
            var points=_dragPoints;int selected=_dragIndex;
            bool commit=_dragMoved&&InMap(x,y)&&_dragSignature==SearchFiles.Hash(Points);
            EndInteraction();if(commit)Save(new List<SearchCheckpoint>(points),selected);
        }
        private MotionVector MapPosition(int x, int y) => new MotionVector((float)WorldX(x), (float)WorldY(y));

        private void BeginZone(int x, int y)
        {
            if (!Editable || !ShowsGeometry(_channel.Latest)) throw new InvalidOperationException("Pause on the loaded map before editing forbidden zones.");
            _zoneAnchor = MapPosition(x, y);
            _zonesAtDrag = Zones;
            var anchor = _zoneAnchor;
            _selectedZone = Array.FindLastIndex(_zonesAtDrag, zone => zone.Contains(anchor));
            if (_selectedZone < 0 && _zonesAtDrag.Length >= SearchOptions.MaxForbiddenZones)
                throw new InvalidOperationException("Delete a forbidden zone before adding another.");
            _zoneDrawing = true;
            _dragX = x; _dragY = y;
            N.SetFocus(_handle);
            N.SetCapture(_handle);
            Refresh();
            N.InvalidateRect(_handle, ref _map, false);
        }

        private void MoveZone(int x, int y)
        {
            if (!_zoneDrawing) return;
            var at = MapPosition(x, y);
            if (_selectedZone >= 0)
            {
                var zone = _zonesAtDrag[_selectedZone];
                float dx = at.X - _zoneAnchor.X, dy = at.Y - _zoneAnchor.Y;
                zone.MinX += dx; zone.MaxX += dx; zone.MinY += dy; zone.MaxY += dy;
                _zonePreview = zone;
            }
            else _zonePreview = ForbiddenZone.Between(_zoneAnchor, at);
            N.InvalidateRect(_handle, ref _map, false);
        }

        private void DropZone(int x, int y)
        {
            if (!_zoneDrawing) return;
            MoveZone(x, y);
            bool moved = _selectedZone >= 0
                ? Math.Abs(x - _dragX) + Math.Abs(y - _dragY) >= 3 * _scale
                : Math.Abs(x - _dragX) >= 3 * _scale && Math.Abs(y - _dragY) >= 3 * _scale;
            var preview = _zonePreview;
            int selected = _selectedZone;
            bool commit = moved && preview.HasValue && InMap(x, y) && Editable && _zonesAtDrag.SequenceEqual(Zones);
            EndInteraction();
            if (!commit) return;
            var zones = new List<ForbiddenZone>(Zones);
            if (selected < 0) { selected = zones.Count; zones.Add(preview.Value); }
            else zones[selected] = preview.Value;
            SaveZones(zones, selected);
        }

        private void SaveZones(List<ForbiddenZone> zones, int selected)
        {
            Send(new Command { Action = "searchForbiddenZones", SearchOptions = new SearchOptions { ForbiddenZones = zones.ToArray() } });
            _selectedZone = selected;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct FileDialog
        {
            public int Size;
            public IntPtr Owner, Instance;
            public string Filter;
            public IntPtr CustomFilter;
            public int MaxCustom, FilterIndex;
            public IntPtr File;
            public int MaxFile;
            public IntPtr FileTitle;
            public int MaxTitle;
            public string Directory, Title;
            public uint Flags;
            public ushort Offset, ExtensionOffset;
            public string Extension;
            public IntPtr Data, Hook, Template, Reserved;
            public int ReservedValue, FlagsEx;
        }
        [DllImport("comdlg32.dll", CharSet = CharSet.Unicode)] private static extern bool GetSaveFileName(ref FileDialog dialog);
        [DllImport("comdlg32.dll", CharSet = CharSet.Unicode)] private static extern bool GetOpenFileName(ref FileDialog dialog);
        [DllImport("comdlg32.dll")] private static extern uint CommDlgExtendedError();

        private void LayoutFile(bool save)
        {
            var view = View;
            if (view == null || Pending || (!save && (!Editable || !view.CanStart))) return;
            EndInteraction();
            var layout = save ? CheckpointLayout.Capture(view.LayoutMap, view.Options) : null;
            Directory.CreateDirectory(view.LayoutDirectory);
            const int capacity = 32768;
            var file = Marshal.AllocHGlobal(capacity * 2);
            try
            {
                Marshal.WriteInt16(file, 0);
                var dialog = new FileDialog { Size = Marshal.SizeOf<FileDialog>(), Owner = _handle,
                    Filter = "Checkpoint maps (*.tasmap)\0*.tasmap\0\0", FilterIndex = 1,
                    File = file, MaxFile = capacity, Directory = view.LayoutDirectory, Extension = "tasmap",
                    Title = save ? "Save checkpoint map" : "Load checkpoint map",
                    // Explorer, keep working directory, hide read-only, require a
                    // real folder and confirm replacement or require an existing file.
                    Flags = 0x80000u | 0x800u | 0x8u | 0x4u | (save ? 2u : 0x1000u) };
                if (!(save ? GetSaveFileName(ref dialog) : GetOpenFileName(ref dialog)))
                {
                    uint error = CommDlgExtendedError();
                    if (error != 0) throw new InvalidOperationException("File picker error " + error + ".");
                    return;
                }
                string path = Marshal.PtrToStringUni(file);
                if (!string.Equals(Path.GetExtension(path), ".tasmap", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("Choose a .tasmap file.");
                if (save)
                {
                    SearchFiles.Write(path, layout);
                    _notice = "Saved " + Path.GetFileName(path);
                }
                else
                {
                    var options = CheckpointLayout.Read(path).Apply(view.LayoutMap, view.Options);
                    Send(new Command { Action = "searchLoadMap", Name = view.LayoutMap, SearchOptions = options });
                    _selected = 0; _selectedZone = -1; _fitAfterLoad = true;
                }
                _error = "";
                Refresh();
            }
            finally { Marshal.FreeHGlobal(file); }
        }

        private void Timeline(SearchView view, bool visible)
        {
            var recorded = visible ? view.Recorded : RouteTimeline.Empty;
            var route = SelectedRoute;
            if (ReferenceEquals(recorded, _recorded) && ReferenceEquals(route, _selectedPreview)) return;
            _recorded = recorded;
            _selectedPreview = route;
            _prediction = route == null ? Array.Empty<MotionVector>() :
                route.Winner && view.Result.Path.Length > 0 ? view.Result.Path : route.Path;
            _join = recorded.Path.Length > 0 ? recorded.Path.Length - 1 : Math.Max(0, view.CapturedStartFrame);
            _first = recorded.Path.Length > 0 ? 0 : _join;
            _last = _join + Math.Max(0, _prediction.Length - 1);
            var slider = _controls[32];
            // Separate 32-bit messages support movies longer than 65,535 frames.
            N.SendMessage(slider, 0x408, IntPtr.Zero, new IntPtr(_last));
            N.SendMessage(slider, 0x407, IntPtr.Zero, new IntPtr(_first));
            N.SendMessage(slider, 0x405, new IntPtr(1), new IntPtr(_last));
            N.EnableWindow(slider, _last > _first);
            UpdateCursor(_last);
        }

        private void UpdateCursor(int cursor)
        {
            _cursor = Math.Max(_first, Math.Min(_last, cursor));
            bool future = _cursor > _join;
            var label = (_cursor == 0 ? "Start" : "Frame " + (_cursor - 1)) + (future ? "  |  Predicted" : "  |  Recorded");
            if (_markers)
            {
                var marks = future ? _selectedPreview?.Markers : _recorded?.Markers;
                if (marks != null) foreach (var mark in marks)
                    if (mark.Cursor == _cursor - (future ? _join : 0)) label += mark.Wallclip ? "  |  Wallclip" : "  |  Jump";
            }
            N.SetWindowText(_controls[33], _last > _first ? label : "No path yet");
            N.SetWindowText(_controls[4], "Recorded in blue   /   Prediction in teal or green" +
                (_markers ? "   /   Jump in yellow   /   Clip in pink" : "   /   Drag the slider or use arrow keys"));
            N.InvalidateRect(_handle, ref _map, false);
        }
        private void Fit(bool fullPath = false)
        {
            if(View==null)return;double minX=View.Player.X-128,maxX=View.Player.X+128,minY=View.Player.Y-128,maxY=View.Player.Y+128;
            foreach(var p in _pickLevel ? View.Levels.Select(pair => pair.Start) : Points)
            {
                float rx = p.Gate?.HalfWidth ?? p.Radius, ry = p.Gate?.HalfHeight ?? p.Radius;
                minX=Math.Min(minX,p.X-rx);maxX=Math.Max(maxX,p.X+rx);minY=Math.Min(minY,p.Y-ry);maxY=Math.Max(maxY,p.Y+ry);
            }
            foreach (var zone in Zones)
            { minX = Math.Min(minX, zone.MinX); maxX = Math.Max(maxX, zone.MaxX); minY = Math.Min(minY, zone.MinY); maxY = Math.Max(maxY, zone.MaxY); }
            if (SelectedRoute is SearchRoutePreview route)
                foreach (var p in route.Path)
                { minX=Math.Min(minX,p.X); maxX=Math.Max(maxX,p.X); minY=Math.Min(minY,p.Y); maxY=Math.Max(maxY,p.Y); }
            if (fullPath && _recorded != null)
                foreach (var p in _recorded.Path)
                { minX=Math.Min(minX,p.X); maxX=Math.Max(maxX,p.X); minY=Math.Min(minY,p.Y); maxY=Math.Max(maxY,p.Y); }
            _centerX=(minX+maxX)*.5;_centerY=(minY+maxY)*.5;
            _zoom=Math.Max(.001,Math.Min(20,Math.Min((_map.Right-_map.Left)/Math.Max(1,maxX-minX),(_map.Bottom-_map.Top)/Math.Max(1,maxY-minY))*.85));
            N.InvalidateRect(_handle,ref _map,false);
        }
        public void Refresh()
        {
            _tooltips?.Refresh();
            if(_handle==IntPtr.Zero||View==null)return;
            var snapshot=_channel.Latest;
            string title="Tas Studio - Checkpoint map - "+snapshot.LoadedMap;
            if(title!=_windowTitle){N.SetWindowText(_handle,title);_windowTitle=title;}
            bool stale = !ShowsGeometry(snapshot);
            bool geometryVisible = !stale;
            if (_geometryVisible != geometryVisible)
            {
                _geometryVisible = geometryVisible;
                N.InvalidateRect(_handle, ref _map, false);
            }
            if(stale&&View.CanStart&&!Pending&&_requestedMapKey!=snapshot.LoadedMapKey)
            {_requestedMapKey=snapshot.LoadedMapKey;Send(new Command{Action="searchMap"});}
            if (_pickLevel && (!Editable || stale || View.MapRevision != _revision))
            {
                _pickLevel = false;
                N.InvalidateRect(_controls[35], IntPtr.Zero, false);
            }
            string signature=_pickLevel ? "levels" : SearchFiles.Hash(Points);
            if(signature!=_signature)
            {
                if (_dragIndex >= 0 && signature != _dragSignature) EndInteraction();
                _signature=signature;N.SendMessage(_controls[5],0x184,IntPtr.Zero,IntPtr.Zero);
                N.SetWindowText(_controls[22], _pickLevel ? "Choose a start (nearest first)" : "Checkpoint order and finish");
                if (_pickLevel)
                {
                    foreach (var choice in _choices)
                    {
                        var start = choice.Start;
                        N.SendText(_controls[5], 0x180, IntPtr.Zero, FormattableString.Invariant($"Level {start.Gate.Course}    {start.X:0}, {start.Y:0}"));
                    }
                }
                else for(int i=0;i<Points.Length;i++)
                {
                    var p = Points[i];
                    string label = p.Gate == null ? FormattableString.Invariant($"{p.X:0.#}, {p.Y:0.#}  r={p.Radius:0.#}") :
                        $"Level {p.Gate.Course} {(p.Gate.Finish ? "finish" : "start")} (pinned)";
                    N.SendText(_controls[5],0x180,IntPtr.Zero,(i+1)+". "+label);
                }
                _selected=Math.Max(Points.Length==0?-1:0,Math.Min(_selected,Points.Length-1));
                if (!_pickLevel) { N.SendMessage(_controls[5],0x186,new IntPtr(_selected),IntPtr.Zero); SelectPoint(); }
                N.InvalidateRect(_handle,IntPtr.Zero,false);
            }
            if(View.MapRevision>0&&_revision!=View.MapRevision){bool first=_revision<0;_revision=View.MapRevision;if(first)Fit();N.InvalidateRect(_handle,IntPtr.Zero,false);}
            if (!_shownZones.SequenceEqual(Zones))
            {
                // A new drag can start after an edit is acknowledged but before
                // the next repaint. Cancel only if its own starting zones changed.
                if (_zoneDrawing && !_zonesAtDrag.SequenceEqual(Zones)) EndInteraction();
                _shownZones = Zones;
                N.InvalidateRect(_handle, ref _map, false);
            }
            if (!Pending && _selectedZone >= Zones.Length) _selectedZone = -1;
            bool showRoutes = View.ResultMapKey == snapshot.LoadedMapKey ||
                View.ReconstructingMap && View.ResultMapKey == View.CapturedMapKey;
            var routes = showRoutes ? View.Result.Routes : Array.Empty<SearchRoutePreview>();
            if (!ReferenceEquals(_routes, routes))
            {
                _routes = routes;
                N.SendMessage(_controls[21],0x184,IntPtr.Zero,IntPtr.Zero);
                for (int i = 0; i < routes.Length; i++)
                {
                    var run = routes[i];
                    string label = run.Winner ? "Winner" : run.SelectedSeed ? "Original selection" : (i+1).ToString(CultureInfo.InvariantCulture);
                    label += $"  {run.Checkpoints}/{View.Result.CheckpointCount}  |  {run.Frames} fr";
                    if (run.Distance > 0) label += "  |  " + run.Distance.ToString("0.#",CultureInfo.InvariantCulture) + " to next";
                    N.SendText(_controls[21],0x180,IntPtr.Zero,label);
                }
                _selectedRoute = routes.Length == 0 ? -1 : 0;
                N.SendMessage(_controls[21],0x186,new IntPtr(_selectedRoute),IntPtr.Zero);
                N.InvalidateRect(_handle,IntPtr.Zero,false);
            }
            bool editable = Editable;
            Timeline(View, geometryVisible);
            if (_fitLevel && !Pending) { _fitLevel = false; Fit(); }
            if (_fitAfterLoad && !Pending)
            {
                _fitAfterLoad = false;
                if (snapshot.Error.Length == 0) { _notice = "Loaded checkpoint map."; SelectPoint(); Fit(); }
                else _error = snapshot.Error;
            }
            N.EnableWindow(_controls[28], !Pending && !stale && (Points.Length + Zones.Length > 0));
            N.EnableWindow(_controls[29], editable && View.CanStart && !stale);
            if ((!editable || stale) && (_dragIndex >= 0 || _zoneDrawing)) EndInteraction();
            bool selected = _selected >= 0 && _selected < Points.Length;
            bool pinned = selected && Points[_selected].Gate != null;
            if (pinned != _unlinkLabel) { _unlinkLabel = pinned; N.SetWindowText(_controls[15], pinned ? "Unlink level" : "Delete point"); }
            bool editPoint = editable && !_pickLevel;
            bool movable = editPoint && selected && !pinned;
            N.EnableWindow(_controls[7],editPoint && !pinned);
            N.EnableWindow(_controls[9],editPoint && !pinned);
            N.EnableWindow(_controls[11],editPoint);
            N.EnableWindow(_controls[12],movable);
            N.EnableWindow(_controls[13],movable && _selected > 0 && Points[_selected-1].Gate == null);
            N.EnableWindow(_controls[14],movable && _selected+1 < Points.Length && Points[_selected+1].Gate == null);
            N.EnableWindow(_controls[15],editPoint && selected);
            N.EnableWindow(_controls[16],editPoint);
            N.EnableWindow(_controls[17],editPoint);
            N.EnableWindow(_controls[35],editable && !stale);
            N.EnableWindow(_controls[23], CanImprove);
            N.EnableWindow(_controls[24], editable && !stale);
            N.EnableWindow(_controls[25], editable && !stale && _zoneMode && _selectedZone >= 0 && _selectedZone < Zones.Length);
            string status=_error.Length>0?_error:stale?"Waiting for current-map geometry. Pause the initialized TAS to capture it.":Pending?"Applying map edit...":_zoneMode?
                $"{Zones.Length} forbidden zones. Drag to draw a zone or move a red zone.":Points.Length==0?"Click the map to place the finish. Solid: blue | Hazard: red | Other: amber":
                Points.Length+" checkpoints. Last is the finish. Drag points to move. Middle-drag to pan. Wheel to zoom.";
            if (_error.Length == 0 && !stale && !Pending && SelectedRoute is SearchRoutePreview shown && !string.IsNullOrEmpty(shown.BlockedBy))
                status = $"Stopped after {shown.Frames} frames. {shown.BlockedBy}";
            if (View.Busy || View.Preview || _zoneMode || _pickLevel) _notice = "";
            if (_error.Length == 0 && !stale && !Pending && !_zoneMode && !View.Busy && !View.Preview)
            {
                if (_pickLevel) status = "Click a gold start or choose a level from the list. Click Level start again to cancel.";
                else if (LevelPair.Linked(Points)) status = $"Level {Points[0].Gate.Course} linked. Click to add points before the finish. Select either gate to unlink.";
            }
            if (_error.Length == 0 && !stale && !Pending && _notice.Length > 0) status = _notice;
            if (_error.Length == 0 && !stale && !Pending && View.RouteReplayStatus.Length > 0)
                status = View.RouteReplayStatus;
            // Avoid invalidating a STATIC control on every 100 ms refresh.
            if(Text(19)!=status)N.SetWindowText(_controls[19],status);
        }
        private IntPtr Procedure(IntPtr hwnd,uint message,IntPtr wp,IntPtr lp)
        {
            try
            {
                int x=(short)(lp.ToInt64()&0xffff),y=(short)((lp.ToInt64()>>16)&0xffff);
                switch(message)
                {
                    case 0x10:EndInteraction();N.DestroyWindow(hwnd);return IntPtr.Zero;
                    case 0x2:_tooltips?.Dispose();_tooltips=null;_handle=IntPtr.Zero;_controls.Clear();return IntPtr.Zero;
                    case 0x5: if (_windowSize.ClientSizeChanged(lp)) Layout(); return IntPtr.Zero;
                    case N.WindowPosChanging: return N.PrepareWindowPosition(hwnd, wp, lp);
                    case N.EnterSizeMove: _windowSize.BeginDrag(); return IntPtr.Zero;
                    case N.ExitSizeMove: _windowSize.EndDrag(hwnd); return IntPtr.Zero;
                    case 0x24:var mm=Marshal.PtrToStructure<N.MinMax>(lp);mm.MinTrack=new N.Point{X=(int)(900*_scale),Y=(int)(660*_scale)};Marshal.StructureToPtr(mm,lp,false);return IntPtr.Zero;
                    case 0x2E0:
                        _scale = (wp.ToInt64() & 0xffff) / 96f;
                        var r = Marshal.PtrToStructure<N.Rect>(lp);
                        Fonts();
                        N.SetWindowPos(hwnd, IntPtr.Zero, r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top,
                            N.NoZOrder | N.NoActivate | N.NoCopyBits);
                        Layout(); return IntPtr.Zero;
                    case 0x111:
                        int id=(int)(wp.ToInt64()&0xffff),code=(int)((wp.ToInt64()>>16)&0xffff);
                        if (id == 27 && code == 0x300 && _controls.ContainsKey(27)) _timerChanged?.Invoke(Text(27));
                        if(id==5&&code==1)
                        {
                            int row=N.SendMessage(_controls[5],0x188,IntPtr.Zero,IntPtr.Zero).ToInt32();
                            if (_pickLevel) { if (row >= 0 && row < _choices.Length) Link(_choices[row]); }
                            else { _selected=row; SelectPoint(); }
                            Refresh();
                            N.InvalidateRect(hwnd,IntPtr.Zero,false);
                        }
                        else if (id == 21 && code == 1)
                        {
                            _selectedRoute = N.SendMessage(_controls[21], 0x188, IntPtr.Zero, IntPtr.Zero).ToInt32();
                            _selectRoute?.Invoke(_routes, _selectedRoute);
                            Refresh();
                            N.InvalidateRect(hwnd, IntPtr.Zero, false);
                        }
                        else if(code==0)Click(id);return IntPtr.Zero;
                    case 0x114: // WM_HSCROLL. Read full position, including during thumb tracking.
                        if (_controls.TryGetValue(32, out var slider) && lp == slider)
                            UpdateCursor(N.SendMessage(slider, 0x400, IntPtr.Zero, IntPtr.Zero).ToInt32());
                        return IntPtr.Zero;
                    case 0x201:
                        if (InMap(x, y) && !_panning)
                        { if (_zoneMode) BeginZone(x, y); else BeginPoint(x, y); }
                        return IntPtr.Zero;
                    case 0x202: if (_zoneDrawing) DropZone(x, y); else DropPoint(x, y); return IntPtr.Zero;
                    case 0x204:case 0x207:if(InMap(x,y)&&_dragIndex<0&&!_zoneDrawing){_panning=true;_panX=x;_panY=y;N.SetCapture(hwnd);}return IntPtr.Zero;
                    case 0x205:case 0x208:if(_panning)EndInteraction();return IntPtr.Zero;
                    case 0x215:case 0x1F:EndInteraction();return IntPtr.Zero;
                    case 0x100:if(wp.ToInt32()==27){EndInteraction();return IntPtr.Zero;}break;
                    case 0x200:
                        if(_panning){_centerX-=(x-_panX)/_zoom;_centerY+=(y-_panY)/_zoom;_panX=x;_panY=y;N.InvalidateRect(hwnd,IntPtr.Zero,false);}
                        else if (_zoneDrawing) MoveZone(x, y);
                        else MovePoint(x, y);
                        return IntPtr.Zero;
                    case 0x20A:
                        if (_dragIndex < 0 && !_zoneDrawing)
                        {
                            _zoom = Math.Max(.001, Math.Min(100, _zoom * Math.Pow(1.2, (short)((wp.ToInt64() >> 16) & 0xffff) / 120.0)));
                            N.InvalidateRect(hwnd, ref _map, false);
                        }
                        return IntPtr.Zero;
                    case 0x2B:
                        var draw = Marshal.PtrToStructure<N.DrawItem>(lp);
                        _theme.Button(draw, selected: draw.Id == 24 && _zoneMode || draw.Id == 30 && _markers || draw.Id == 35 && _pickLevel);
                        return new IntPtr(1);
                    case 0x133:case 0x134:case 0x135:case 0x138:uint c=message==0x133||message==0x134?NativeTheme.Input:NativeTheme.Back;N.SetBkColor(wp,c);N.SetTextColor(wp,NativeTheme.Text);return _theme.Brush(c);
                    case 0x14:return new IntPtr(1);
                    case 0xF:Paint(hwnd);return IntPtr.Zero;
                }
            }
            catch(Exception e){_error=e.Message;if(_controls.ContainsKey(19))N.SetWindowText(_controls[19],_error);}
            return N.DefWindowProc(hwnd,message,wp,lp);
        }
        private void Paint(IntPtr hwnd)
        {
            var dc=N.BeginPaint(hwnd,out var paint);IntPtr memory=IntPtr.Zero,bitmap=IntPtr.Zero,oldBitmap=IntPtr.Zero;
            try
            {
                N.GetClientRect(hwnd,out var area);if(area.Right<1||area.Bottom<1)return;
                memory=N.CreateCompatibleDC(dc);bitmap=N.CreateCompatibleBitmap(dc,area.Right,area.Bottom);oldBitmap=N.SelectObject(memory,bitmap);
                N.FillRect(memory,ref area,_theme.Brush(NativeTheme.Back));var map=_map;N.FillRect(memory,ref map,_theme.Brush(NativeTheme.Input));
                int saved=N.SaveDC(memory);N.IntersectClipRect(memory,map.Left,map.Top,map.Right,map.Bottom);
                try
                {
                    var snapshot = _channel.Latest;
                    if (ShowsGeometry(snapshot)) DrawZones(memory, snapshot.Search.Options.ForbiddenZones);
                    foreach(var body in ShowsGeometry(snapshot) ? snapshot.Search.Geometry : Array.Empty<SearchBody>())
                    {
                        if(body.MaxX<WorldX(map.Left)||body.MinX>WorldX(map.Right)||body.MaxY<WorldY(map.Bottom)||body.MinY>WorldY(map.Top))continue;
                        uint color=body.PhysicsBox?0xFF88D6u:body.Kind=="solid"?NativeTheme.Blue:body.Kind=="hazard"?NativeTheme.Red:NativeTheme.Amber;
                        DrawOutline(memory,body,color);
                    }
                    if (_recorded?.Path.Length > 0)
                        DrawRoute(memory, _recorded.Path, 0xFF9955, _cursor);
                    if (_selectedPreview is SearchRoutePreview route && _prediction.Length > 0)
                    {
                        uint color = route.Winner ? NativeTheme.Green : NativeTheme.Accent;
                        DrawRoute(memory, _prediction, color, _cursor - _join);
                        var end = _prediction[_prediction.Length-1];
                        Circle(memory,ScreenX(end.X),ScreenY(end.Y),(int)(5*_scale),
                            string.IsNullOrEmpty(route.BlockedBy) ? color : NativeTheme.Red);
                    }
                    var points=DrawPoints;
                    for(int i=0;i<points.Length;i++)
                    {
                        var p=points[i];if(i>0)Line(memory,ScreenX(points[i-1].X),ScreenY(points[i-1].Y),ScreenX(p.X),ScreenY(p.Y),NativeTheme.Muted);
                        if (p.Gate != null) { DrawGate(memory, p); continue; }
                        int px=ScreenX(p.X),py=ScreenY(p.Y),radius=(int)Math.Min(100000,Math.Max(4,p.Radius*_zoom));
                        Circle(memory,px,py,radius,i==_selected?NativeTheme.Amber:NativeTheme.Green);
                        var label=new N.Rect{Left=px-18,Top=py-13,Right=px+18,Bottom=py+13};_theme.Box(memory,label,NativeTheme.Back,5);
                        _theme.Label(memory,label,(i+1).ToString(),NativeTheme.Text,_theme.Normal,0x8825);
                    }
                    if(View!=null){int px=ScreenX(View.Player.X),py=ScreenY(View.Player.Y);Line(memory,px-7,py,px+7,py,NativeTheme.Accent);Line(memory,px,py-7,px,py+7,NativeTheme.Accent);}
                    if (_markers)
                    {
                        if (_recorded != null) DrawEvents(memory, _recorded.Path, _recorded.Markers);
                        if (_selectedPreview != null) DrawEvents(memory, _prediction, _selectedPreview.Markers);
                    }
                    var track = _cursor < _join || _prediction.Length == 0 ? _recorded?.Path : _prediction;
                    int index = track == _prediction ? _cursor - _join : _cursor;
                    if (track != null && index >= 0 && index < track.Length)
                    {
                        int x = ScreenX(track[index].X), y = ScreenY(track[index].Y);
                        Circle(memory, x, y, (int)(9 * _scale), NativeTheme.Back);
                        Circle(memory, x, y, (int)(8 * _scale), NativeTheme.Text);
                    }
                    if (_pickLevel && ShowsGeometry(snapshot))
                        foreach (var pair in snapshot.Search.Levels) DrawGate(memory, pair.Start);
                }
                finally{N.RestoreDC(memory,saved);}
                N.BitBlt(dc,0,0,area.Right,area.Bottom,memory,0,0,0x00CC0020);
            }
            finally{if(oldBitmap!=IntPtr.Zero)N.SelectObject(memory,oldBitmap);if(bitmap!=IntPtr.Zero)N.DeleteObject(bitmap);if(memory!=IntPtr.Zero)N.DeleteDC(memory);N.EndPaint(hwnd,ref paint);}
        }
        private bool GateHit(SearchCheckpoint p, int x, int y) =>
            Math.Abs(ScreenX(p.X)-x) <= GateLabelWidth(p)*_scale && Math.Abs(ScreenY(p.Y)-y) <= 12*_scale ||
            Math.Abs(WorldX(x)-p.X) <= p.Gate.HalfWidth && Math.Abs(WorldY(y)-p.Y) <= p.Gate.HalfHeight;

        private static int GateLabelWidth(SearchCheckpoint point) => point.Gate.Course >= 1000 ? 57 : 38;

        private void DrawGate(IntPtr dc, SearchCheckpoint point)
        {
            var g = point.Gate;
            uint color = g.Finish ? NativeTheme.Green : NativeTheme.Amber;
            int l = ScreenX(point.X-g.HalfWidth), r = ScreenX(point.X+g.HalfWidth);
            int t = ScreenY(point.Y+g.HalfHeight), b = ScreenY(point.Y-g.HalfHeight);
            Line(dc,l,t,r,t,color); Line(dc,r,t,r,b,color); Line(dc,r,b,l,b,color); Line(dc,l,b,l,t,color);
            int x = ScreenX(point.X), y = ScreenY(point.Y), w = (int)(GateLabelWidth(point)*_scale), h = (int)(12*_scale);
            var label = new N.Rect { Left=x-w, Right=x+w, Top=y-h, Bottom=y+h };
            _theme.Box(dc, label, NativeTheme.Back, 5);
            _theme.Label(dc, label, (g.Finish ? "Finish " : "Start ") + g.Course, color, _theme.Normal, 0x8825);
        }

        private void DrawZones(IntPtr dc, ForbiddenZone[] zones)
        {
            if (zones.Length == 0 && !_zonePreview.HasValue) return;
            if (_zoneHatch == IntPtr.Zero) _zoneHatch = N.CreateHatchBrush(2, 0x423381); // HS_FDIAGONAL
            int mode = N.SetBkMode(dc, 1);
            try
            {
                for (int i = 0; i < zones.Length; i++)
                {
                    if (_zonePreview.HasValue && i == _selectedZone) continue;
                    DrawZone(dc, zones[i], _zoneMode && i == _selectedZone);
                }
                if (_zonePreview.HasValue) DrawZone(dc, _zonePreview.Value, true);
            }
            finally { N.SetBkMode(dc, mode); }
        }

        private void DrawZone(IntPtr dc, ForbiddenZone zone, bool selected)
        {
            var bounds = new N.Rect { Left = ScreenX(zone.MinX), Right = ScreenX(zone.MaxX),
                Top = ScreenY(zone.MaxY), Bottom = ScreenY(zone.MinY) };
            if (bounds.Right <= _map.Left || bounds.Left >= _map.Right ||
                bounds.Bottom <= _map.Top || bounds.Top >= _map.Bottom) return;
            N.FillRect(dc, ref bounds, _zoneHatch);
            uint color = selected ? NativeTheme.Amber : NativeTheme.Red;
            Line(dc, bounds.Left, bounds.Top, bounds.Right, bounds.Top, color);
            Line(dc, bounds.Right, bounds.Top, bounds.Right, bounds.Bottom, color);
            Line(dc, bounds.Right, bounds.Bottom, bounds.Left, bounds.Bottom, color);
            Line(dc, bounds.Left, bounds.Bottom, bounds.Left, bounds.Top, color);
        }
        private void DrawOutline(IntPtr dc,SearchBody body,uint color)
        {
            if(body.Vertices.Length>0){for(int i=0;i<body.Vertices.Length;i++){var a=body.Vertices[i];var b=body.Vertices[(i+1)%body.Vertices.Length];Line(dc,ScreenX(a.X),ScreenY(a.Y),ScreenX(b.X),ScreenY(b.Y),color);}}
            else{int x=ScreenX(body.MinX),y=ScreenY(body.MaxY),right=ScreenX(body.MaxX),bottom=ScreenY(body.MinY);Line(dc,x,y,right,y,color);Line(dc,right,y,right,bottom,color);Line(dc,right,bottom,x,bottom,color);Line(dc,x,bottom,x,y,color);}
        }
        private static void Line(IntPtr dc,int x,int y,int x2,int y2,uint color)
        {var pen=N.CreatePen(0,1,color);var old=N.SelectObject(dc,pen);N.MoveToEx(dc,x,y,IntPtr.Zero);N.LineTo(dc,x2,y2);N.SelectObject(dc,old);N.DeleteObject(pen);}
        private void DrawEvents(IntPtr dc, MotionVector[] path, RouteMarker[] events)
        {
            foreach (var mark in events)
            {
                if (mark.Cursor < 0 || mark.Cursor >= path.Length) continue;
                var at = path[mark.Cursor];
                int x = ScreenX(at.X), y = ScreenY(at.Y);
                if (!InMap(x, y)) continue;
                if (mark.Wallclip) Circle(dc, x, y, (int)(6 * _scale), 0xCA62FF);
                else
                {
                    int r = (int)(5 * _scale);
                    Line(dc, x - r, y + r, x, y - r, NativeTheme.Amber);
                    Line(dc, x + r, y + r, x, y - r, NativeTheme.Amber);
                }
            }
        }
        private void DrawRoute(IntPtr dc, MotionVector[] path, uint color, int cursor)
        {
            var pen = N.CreatePen(0, (int)Math.Max(2, 2 * _scale), color);
            var later = N.CreatePen(0, 1, NativeTheme.Muted);
            var old = N.SelectObject(dc,pen);
            try
            {
                int x = ScreenX(path[0].X), y = ScreenY(path[0].Y);
                N.MoveToEx(dc,x,y,IntPtr.Zero);
                int fade = Math.Max(0, cursor) + 1;
                for (int i = 1; i < path.Length; i++)
                {
                    if (i == fade) N.SelectObject(dc,later);
                    int nextX = ScreenX(path[i].X), nextY = ScreenY(path[i].Y);
                    if (x == nextX && y == nextY) continue;
                    x = nextX; y = nextY;
                    N.LineTo(dc,x,y);
                }
            }
            finally { N.SelectObject(dc,old);N.DeleteObject(pen);N.DeleteObject(later); }
        }
        private static void Circle(IntPtr dc,int x,int y,int radius,uint color)
        {var pen=N.CreatePen(0,2,color);var old=N.SelectObject(dc,pen);var brush=N.SelectObject(dc,N.GetStockObject(5));N.Ellipse(dc,x-radius,y-radius,x+radius,y+radius);N.SelectObject(dc,brush);N.SelectObject(dc,old);N.DeleteObject(pen);}
        public void Dispose()
        {
            if (_handle != IntPtr.Zero) N.DestroyWindow(_handle);
            if (_className != null) { N.UnregisterClass(_className, N.GetModuleHandle(null)); _className = null; }
            if (_zoneHatch != IntPtr.Zero) { N.DeleteObject(_zoneHatch); _zoneHatch = IntPtr.Zero; }
            _theme.Dispose();
        }
    }
}
