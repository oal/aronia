using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Aronia.Hosting;

namespace Aronia.AspNetCore;

/// <summary>
/// Runs every options validator registered with startup validation before endpoints are mapped, and reports their
/// failures together: one <see cref="AroniaStartupException"/> listing each failure on its own line, logged as one
/// critical message, and a non-zero exit in a running host without a stack trace. A module takes part by registering
/// <c>IValidateOptions&lt;T&gt;</c> and calling <c>ValidateOnStart()</c> on its options, as Aronia's own options do.
/// </summary>
internal static class AroniaStartupValidation
{
    private const string ReportedKey = "Aronia.Startup.Reported";
    private const string LoggerKey = "Aronia.Startup.LoggerFactory";
    private static int _handlerInstalled;
    private static readonly ConditionalWeakTable<IServiceProvider, ValidationState> States = new();

    private sealed class ValidationState
    {
        public bool Complete { get; set; }

        public string? Failure { get; set; }
    }

    /// <summary>Validates the host's configuration before mapping an endpoint surface, or throws one exception that lists every configuration failure.</summary>
    public static void Validate(IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        Validate(endpoints.ServiceProvider);
    }

    /// <summary>Validates the host's configuration, or throws one exception that lists every configuration failure.</summary>
    /// <param name="log">Whether a configuration failure is also logged critically, as startup does. A caller that reports it itself passes false.</param>
    public static void Validate(IServiceProvider services, bool log = true)
    {
        if (log)
        {
            InstallUnhandledHandler();
        }
        var state = States.GetValue(services, static _ => new ValidationState());
        lock (state)
        {
            // Every map entry point validates, and MapAronia calls the others: once per app is enough, and a repeated call
            // after a failure throws the same report without logging it a second time.
            if (state.Complete)
            {
                if (state.Failure is { } previous)
                {
                    throw CreateError(services, previous, log: false);
                }
                return;
            }
            IStartupValidator? validator = services.GetService<SchemaCheckStartupValidation>()?.Validator ?? services.GetService<IStartupValidator>();
            if (validator is null)
            {
                state.Complete = true;
                return;
            }
            try
            {
                validator.Validate();
                state.Complete = true;
            }
            catch (Exception ex) when (Failures(ex) is { } failures)
            {
                var lines = failures.Distinct(StringComparer.Ordinal).ToList();
                var message = "Aronia can't start: fix these configuration settings:\n" + string.Join("\n", lines.Select(line => "  - " + line));
                state.Failure = message;
                state.Complete = true;
                throw CreateError(services, message, log);
            }
        }
    }

    private static AroniaStartupException CreateError(IServiceProvider services, string message, bool log)
    {
        var error = new AroniaStartupException(message);
        error.Data[ReportedKey] = true;
        var loggerFactory = services.GetService<ILoggerFactory>();
        error.Data[LoggerKey] = loggerFactory;
        if (log)
        {
            loggerFactory?.CreateLogger("Aronia.Startup").LogCritical("{Message}", message);
        }
        return error;
    }

    /// <summary>The failure messages of an options-validation exception (possibly aggregated), or null for another exception.</summary>
    private static List<string>? Failures(Exception exception)
    {
        switch (exception)
        {
            case AggregateException aggregate:
                var failures = new List<string>();
                foreach (var inner in aggregate.InnerExceptions)
                {
                    if (Failures(inner) is not { } messages)
                    {
                        return null;
                    }
                    failures.AddRange(messages);
                }
                return failures;
            case OptionsValidationException validation:
                return [.. validation.Failures];
            default:
                return null;
        }
    }

    /// <summary>
    /// An unhandled configuration failure has already been logged critically; exit non-zero without the runtime's
    /// stack trace. Tests that expect the exception catch it before it reaches the unhandled handler.
    /// </summary>
    private static void InstallUnhandledHandler()
    {
        if (Interlocked.Exchange(ref _handlerInstalled, 1) != 0)
        {
            return;
        }
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is AroniaStartupException exception && exception.Data.Contains(ReportedKey))
            {
                // Disposing the factory flushes the console logger's queue before the process exits.
                (exception.Data[LoggerKey] as ILoggerFactory)?.Dispose();
                Environment.Exit(1);
            }
        };
    }
}

/// <summary>
/// Keeps the options startup validator for <c>schema check</c> after removing its <see cref="IStartupValidator"/> registration, so the host's
/// own start does not validate and abort before the check reports it itself.
/// </summary>
internal sealed class SchemaCheckStartupValidation(IStartupValidator? validator)
{
    public IStartupValidator? Validator { get; } = validator;
}

/// <summary>Checks <c>Aronia:RateLimits</c> at startup (docs/spec/02-architecture.md, 06's rate limits).</summary>
internal sealed class RateLimitOptionsValidator : IValidateOptions<Aronia.RateLimits.RateLimitOptions>
{
    public ValidateOptionsResult Validate(string? name, Aronia.RateLimits.RateLimitOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var failures = options.Problems();
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}

/// <summary>Checks <c>Aronia:Media</c> at startup: the key transforms and files are signed with.</summary>
internal sealed class MediaOptionsValidator : IValidateOptions<Aronia.Media.MediaOptions>
{
    public ValidateOptionsResult Validate(string? name, Aronia.Media.MediaOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options.SigningKeyProblem is { } problem ? ValidateOptionsResult.Fail(problem) : ValidateOptionsResult.Success;
    }
}
