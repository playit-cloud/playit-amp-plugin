using ModuleShared;
using PlayitPlugin.Core;

namespace PlayitPlugin.Amp
{
    internal sealed class AmpLog : IPluginLog
    {
        private readonly ILogger _log;

        public AmpLog(ILogger log)
        {
            _log = log;
        }

        public void Info(string message)
        {
            _log.Info(message);
        }

        public void Warning(string message)
        {
            _log.Warning(message);
        }

        public void Error(string message)
        {
            _log.Error(message);
        }
    }
}
