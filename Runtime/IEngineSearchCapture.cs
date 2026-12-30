using Igtap.Tas.Core.Search;

namespace Igtap.Tas.Runtime
{
    internal interface IEngineSearchCapture
    {
        void CaptureEngineStart(TasSession session, SearchJob job, string directory);
    }
}
