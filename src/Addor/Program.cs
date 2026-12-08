using Addor.Infrastructure;
using Addor.Core.Infrastructure;
using Addor.Shell;
using Addor.Core.Shell;
using Addor.Tray;
using Addor.Core.Tray;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Addor;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (!SingleInstanceGuard.TryAcquire(SingleInstanceGuard.DefaultMutexName, out var instanceGuard))
        {
            return 0;
        }

        using (instanceGuard)
        using (IHost host = AppHostBuilder.BuildHost(args))
        {
            var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Addor.Program");
            var lifecycle = host.Services.GetRequiredService<IAppLifecycle>();
            var shellLogger = host.Services.GetRequiredService<ILogger<HiddenTrayApplication>>();
            var trayController = host.Services.GetRequiredService<ITrayController>();

            var app = new HiddenTrayApplication(host, shellLogger, lifecycle, trayController);
            using var exceptionSubscription = UnhandledExceptionWiring.Attach(app, logger, lifecycle);

            try
            {
                return app.Run();
            }
            catch (Exception ex)
            {
                UnhandledExceptionWiring.LogUnhandledException(logger, "Program.Main", ex, isTerminating: true);
                return 1;
            }
        }
    }
}
