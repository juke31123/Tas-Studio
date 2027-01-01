using System;
using System.IO;
using Newtonsoft.Json;

namespace Igtap.Tas.Core.Search
{
    // A layout is reusable across recordings and frame rates. Scene handles
    // and loader generations are session-local and must never be its identity.
    public sealed class CheckpointLayout
    {
        [JsonProperty(Required = Required.Always)] public int Version;
        [JsonProperty(Required = Required.Always)] public string Map;
        [JsonProperty(Required = Required.Always)] public SearchCheckpoint[] Points;
        [JsonProperty(Required = Required.Always)] public ForbiddenZone[] Zones;

        public static string Identity(TasStartSetup setup, string scene) =>
            setup?.IsCustomMap == true ? "custom/" + setup.CustomMapId + "/" + setup.CustomMapHash :
            "game/" + scene + "/" + (setup?.Course ?? 0);

        public static CheckpointLayout Capture(string map, SearchOptions options)
        {
            var copy = options.Copy();
            var layout = new CheckpointLayout { Version = LevelPair.Linked(copy.Checkpoints) ? 2 : 1, Map = map, Points = copy.Checkpoints, Zones = copy.ForbiddenZones };
            layout.Apply(map, options);
            return layout;
        }

        public SearchOptions Apply(string map, SearchOptions current)
        {
            if (Version != 1 && Version != 2) throw new InvalidDataException("Unsupported checkpoint map version.");
            if (string.IsNullOrEmpty(map) || Map != map)
                throw new InvalidDataException("This layout belongs to a different course, custom map or map revision.");
            if (Points == null || Points.Length > 64 || Zones == null || Points.Length + Zones.Length == 0)
                throw new InvalidDataException("Save at least one checkpoint or zone, with up to 64 checkpoints.");
            var next = current.Copy();
            next.Checkpoints = Array.ConvertAll(Points, point => {
                if (point == null) throw new InvalidDataException("Missing checkpoint.");
                point.Validate();
                return point.Copy();
            });
            LevelPair.ValidateRoute(next.Checkpoints);
            if (Version == 1 && LevelPair.Linked(next.Checkpoints)) throw new InvalidDataException("This layout lacks level trigger support.");
            next.ForbiddenZones = (ForbiddenZone[])Zones.Clone();
            next.ValidateForbiddenZones();
            if (Points.Length > 0)
            {
                var finish = Points[Points.Length - 1];
                next.GoalX = finish.X; next.GoalY = finish.Y; next.GoalRadius = finish.Radius;
                next.GoalSet = true;
            }
            return next;
        }

        public static CheckpointLayout Read(string file) => SearchFiles.Read<CheckpointLayout>(file, 128 * 1024);
    }
}
