using System;
namespace IGTAP.EngineSim
{
    public sealed partial class Simulation
    {
        private float[][] _studioCheckpoints=Array.Empty<float[]>();
        private int _studioCheckpoint;
        private courseScript _studioCourse;
        public bool StudioCourseTracking => _studioCourse != null && Tracking(_studioCourse);
        public bool StudioCourseFinished { get; private set; }

        public void BindStudioCourse(int id, int? number)
        {
            if (!World.Objects.TryGetValue(id, out var item) || !(item is courseScript course) ||
                Array.IndexOf(Courses, course) < 0 || (number.HasValue && course.courseNumber != number.Value))
                throw new InvalidOperationException("The selected level is missing from the captured world. Refresh the checkpoint map.");
            _studioCourse = course;
            StudioCourseFinished = false;
        }
        public bool StudioHasCheckpoints=>_studioCheckpoints.Length>0;
        public int StudioCheckpoint=>_studioCheckpoint;
        public void ConfigureStudioCheckpoints(float[][] points)
        {
            _studioCheckpoints=Array.ConvertAll(points,p=>(float[])p.Clone());_studioCheckpoint=0;AdvanceStudioCheckpoint();
        }
        private void AdvanceStudioCheckpoint()
        {
            var body=Physics.PlayerBody();var origin=WorldOriginInScene;
            if (_studioCourse != null && _studioCheckpoints.Length > 0 && _studioCheckpoints[0][3] == 1 &&
                !StudioCourseTracking && !StudioCourseFinished) _studioCheckpoint = 0;
            while(_studioCheckpoint<_studioCheckpoints.Length)
            {
                if (_studioCheckpoint == _studioCheckpoints.Length - 1 && Player.pauseMenu.menuOpen) break;
                var p=_studioCheckpoints[_studioCheckpoint];double x=body.px-origin.x-p[0],y=body.py-origin.y-p[1];
                // 0 = ordinary point, 1 = level start, 2 = successful course finish.
                if (p[3] == 1 ? !StudioCourseTracking && !StudioCourseFinished :
                    p[3] == 2 ? !StudioCourseFinished : x*x+y*y>p[2]*p[2]) break;
                _studioCheckpoint++;
            }
        }
        private bool StudioCheckpointsComplete=>!StudioHasCheckpoints || _studioCheckpoint==_studioCheckpoints.Length;
    }
}
