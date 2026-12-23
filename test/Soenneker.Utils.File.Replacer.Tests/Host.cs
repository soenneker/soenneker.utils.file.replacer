using Soenneker.Utils.Directory.Registrars;
using Soenneker.Utils.File.Registrars;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using Soenneker.TestHosts.Unit;
using Soenneker.Utils.Test;
using Soenneker.Utils.File.Replacer.Registrars;

namespace Soenneker.Utils.File.Replacer.Tests;

public sealed class Host : UnitTestHost
{
    public override Task InitializeAsync()
    {
        SetupIoC(Services);

        return base.InitializeAsync();
    }

    private static void SetupIoC(IServiceCollection services)
    {
        services.AddDirectoryUtilAsSingleton();
        services.AddFileUtilAsSingleton();
        services.AddLogging(builder =>
        {
            builder.AddSerilog(dispose: false);
        });

        IConfiguration config = TestUtil.BuildConfig();
        services.AddSingleton(config);

        services.AddFileReplacerAsScoped();
    }
}
