using System;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Threading.Tasks;
using ModuleShared;
using PlayitPlugin.Amp;
using PlayitPlugin.Core;

namespace PlayitPlugin
{
    /// <summary>
    /// AMP's entry point. AMP creates the AMPPlugin subclass in the namespace named after the plugin and passes
    /// the services its constructor asks for.
    /// </summary>
    public class PluginMain : AMPPlugin
    {
        private readonly ILogger _log;
        private readonly IFeatureManager _features;
        private readonly IAMPInstanceInfo _instance;
        private readonly ITokenRequester _tokens;
        private PlayitService? _service;
        private HttpClient? _http;

        public PluginMain(ILogger log, IFeatureManager features, IAMPInstanceInfo instance, ITokenRequester tokens)
        {
            _log = log;
            _features = features;
            _instance = instance;
            _tokens = tokens;
        }

        public override bool HasFrontendContent => true;

        internal PlayitService Service => _service ?? throw new InvalidOperationException("the playit plugin has not started");

        public override Task<WebMethodsBase> InitAsync()
        {
            return Task.FromResult<WebMethodsBase>(new WebMethods(this));
        }

        /// <summary>Runs after every plugin's InitAsync, so ADS's instance manager feature is registered by now.</summary>
        public override Task PostInitAsync()
        {
            var version = typeof(PluginMain).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";
            var dataDirectory = Path.Combine(_instance.InstanceDirectory, "playit");
            Directory.CreateDirectory(dataDirectory);
            var endpoints = PlayitEndpoints.Load(dataDirectory);
            var paths = new PluginPaths(dataDirectory, endpoints);

            var log = new FileLog(new AmpLog(_log), paths.PluginLogFile);
            if (!endpoints.IsProduction)
            {
                log.Warning($"Using playit API {endpoints.ApiBase} and website {endpoints.WebBase} from {PlayitEndpoints.OverrideFile}.");
            }

            if (endpoints.PlayitdPath != null)
            {
                log.Warning($"Running playitd {endpoints.PlayitdPath} from {PlayitEndpoints.OverrideFile}, without download or hash check.");
            }

            _http = PlayitApi.CreateHttpClient($"playit-amp-plugin/{version}");
            _service = new PlayitService(paths, endpoints, _http, new AmpGamePortSource(_features, log), new AmpInstanceRestarter(_features, _tokens), log, version);

            /* AMP has no plugin shutdown hook. Without this, playitd outlives AMP until the next start kills it. */
            AppDomain.CurrentDomain.ProcessExit += (_, _) => _service.Dispose();

            _service.Start();
            return Task.CompletedTask;
        }
    }
}
