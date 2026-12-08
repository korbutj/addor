using Addor.Core.Shell;
using System.Windows.Threading;
using Microsoft.Extensions.Logging;

namespace Addor.Shell;

/// <summary>
/// Subscribes to global AppDomain, TaskScheduler, and WPF Dispatcher unhandled exception hooks.
/// </summary>
public static class UnhandledExceptionWiring
{
    public static void LogUnhandledException(
        ILogger logger,
        string source,
        Exception? exception,
        bool isTerminating)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentException.ThrowIfNullOrWhiteSpace(source);

        if (isTerminating)
        {
            logger.LogCritical(
                exception,
                "Unhandled terminating exception from {Source}",
                source);
        }
        else
        {
            logger.LogError(
                exception,
                "Unhandled exception from {Source}",
                source);
        }
    }

    public static IDisposable Attach(
        System.Windows.Application? app,
        ILogger logger,
        IAppLifecycle? lifecycle = null)
    {
        ArgumentNullException.ThrowIfNull(logger);

        void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            LogUnhandledException(
                logger,
                "AppDomain.UnhandledException",
                e.ExceptionObject as Exception,
                e.IsTerminating);
        }

        void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            LogUnhandledException(
                logger,
                "TaskScheduler.UnobservedTaskException",
                e.Exception,
                isTerminating: false);
            e.SetObserved();
        }

        void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            LogUnhandledException(
                logger,
                "Application.DispatcherUnhandledException",
                e.Exception,
                isTerminating: false);
            e.Handled = true;

            if (e.Exception is OutOfMemoryException or StackOverflowException)
            {
                lifecycle?.RequestShutdown();
            }
        }

        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        if (app is not null)
        {
            app.DispatcherUnhandledException += OnDispatcherUnhandledException;
        }

        return new Subscription(() =>
        {
            AppDomain.CurrentDomain.UnhandledException -= OnDomainUnhandledException;
            TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;

            if (app is not null)
            {
                app.DispatcherUnhandledException -= OnDispatcherUnhandledException;
            }
        });
    }

    private sealed class Subscription(Action disposeAction) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                disposeAction();
            }
        }
    }
}
