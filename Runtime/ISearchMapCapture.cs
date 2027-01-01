using Igtap.Tas.Core.Search;
namespace Igtap.Tas.Runtime
{
    internal interface ISearchMapCapture {SearchBody[] CaptureSearchMap(TasSession session);}
    internal interface ILevelCapture
    {
        LevelPair[] CaptureLevels();
        bool IsTrackingLevel(int componentId);
    }
}
