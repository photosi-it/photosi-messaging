using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace PhotoSiMessaging;

// `--run-job <Name>`: runs one job in-process and exits, for a k8s Job or a shell. An AddJob job (the new flow: the
// CronJob runs `--run-job <name>`) runs on its /_job/<name> route, mapped only in this process; a MapJob job on the
// very pubSub endpoint the sidecar would POST its trigger message to. Either way the handler gets the same DI scope
// (DbContext, IMessagingClient, ...), parameter binding and 550/500 fault mapping as a message. Nothing else starts:
// no Kestrel, no hosted services, no /_init — nothing listens, nothing consumes.
public static class MessagingJobRunner
{
    internal const int ExitOk = 0;
    internal const int ExitJobFailed = 1;
    internal const int ExitUsage = 2;

    private const string RunJobArgument = "--run-job";

    // Root span of a --run-job run: nothing else opens one. The in-memory request skips ASP.NET's hosting layer (no
    // request span) and no sidecar consumed a message (no sidecar.consume_pubsub), so without it every query and
    // publish of the handler would be a trace of its own. Plain System.Diagnostics, no vendor package: Datadog's
    // tracer turns it into a span with DD_TRACE_OTEL_ENABLED=true, an OpenTelemetry SDK listening to this source too.
    internal static readonly ActivitySource ActivitySource = new("PhotoSiMessaging");

    // Replaces app.Run() in Program.cs:  `return await app.RunMessagingAsync();`
    // Without --run-job it runs the service as usual; with it, it runs that job and returns its exit code.
    public static async Task<int> RunMessagingAsync(this WebApplication app)
    {
        var jobName = GetRunJobName(Environment.GetCommandLineArgs());
        if (jobName is null)
        {
            await app.RunAsync();
            // Main's return value overrides Environment.ExitCode: hand back whatever the run set
            return Environment.ExitCode;
        }

        // SIGTERM (k8s activeDeadlineSeconds, eviction, Job deleted) and Ctrl+C cancel the handler's
        // CancellationToken instead of killing the process mid-write. A second signal kills it as usual.
        using var cancellation = new CancellationTokenSource();
        using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Cancel);
        using var sigint = PosixSignalRegistration.Create(PosixSignal.SIGINT, Cancel);

        // disposed at the end like RunAsync does: the logging providers (Sentry included) flush
        await using (app)
        {
            return await RunJobAsync(app, jobName, cancellation.Token);
        }

        void Cancel(PosixSignalContext context)
        {
            if (cancellation.IsCancellationRequested)
            {
                return;
            }

            context.Cancel = true;
            cancellation.Cancel();
        }
    }

    // "--run-job <Name>" or "--run-job=<Name>" -> Name; "--run-job" with no value -> ""; absent -> null.
    // The "=" form matters: unrecognized, it would silently start the service and hang the k8s Job.
    internal static string? GetRunJobName(IReadOnlyList<string> args)
    {
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] == RunJobArgument)
            {
                return i + 1 < args.Count ? args[i + 1] : "";
            }

            if (args[i].StartsWith(RunJobArgument + "=", StringComparison.Ordinal))
            {
                return args[i][(RunJobArgument.Length + 1)..];
            }
        }

        return null;
    }

    // The app is built and mapped but never started: the job's RequestDelegate runs on an in-memory HttpContext.
    internal static async Task<int> RunJobAsync(WebApplication app, string jobName, CancellationToken cancellationToken)
    {
        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(MessagingJobRunner).FullName!);

        var jobs = ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(source => source.Endpoints)
            .Select(endpoint => (Endpoint: endpoint, Metadata: endpoint.Metadata.GetMetadata<JobEndpointMetadata>()))
            .Where(job => job.Metadata is not null)
            .ToList();
        var matches = jobs.Where(job => job.Metadata!.Name == jobName).ToList();
        if (matches.Count != 1)
        {
            logger.LogCritical("--run-job {Job}: {Count} jobs with that name, expected one. Declared jobs: {Jobs}",
                jobName, matches.Count, string.Join(", ", jobs.Select(job => job.Metadata!.Name)));
            return ExitUsage;
        }

        var (endpoint, metadata) = matches[0];
        var job = metadata!;

        await using var scope = app.Services.CreateAsyncScope();
        var context = NewJobRequest(scope.ServiceProvider, job, cancellationToken);

        // started before the handler, so Activity.Current flows into it: the auto-instrumented spans become children
        var resource = job.Resource;
        using var activity = ActivitySource.StartActivity(resource);
        activity?.SetTag("operation.name", "messaging.job"); // Datadog: the span name (else "internal")
        activity?.SetTag("resource.name", resource);
        activity?.SetTag("messaging.job.directory", job.Directory); // MapJob only: null adds no tag
        activity?.SetTag("messaging.job.name", job.Name);

        logger.LogInformation("Running job {Job}", resource);
        var elapsed = Stopwatch.StartNew();
        try
        {
            await endpoint.RequestDelegate!(context);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Job {Job} cancelled after {Elapsed}", resource, elapsed.Elapsed);
            activity?.SetStatus(ActivityStatusCode.Error, "cancelled");
            return ExitJobFailed;
        }
        catch (Exception ex)
        {
            // what escapes the endpoint filters, e.g. a parameter that fails binding (a body an AddJob job doesn't get)
            logger.LogError(ex, "Job {Job} crashed with {ExceptionType}", resource, ex.GetType().Name);
            activity?.AddException(ex);
            activity?.SetStatus(ActivityStatusCode.Error, $"{ex.GetType().Name}: {ex.Message}");
            return ExitJobFailed;
        }

        var status = context.Response.StatusCode;
        activity?.SetTag("messaging.job.status", status);
        if (status is >= 200 and < 300)
        {
            logger.LogInformation("Job {Job} completed in {Elapsed}", resource, elapsed.Elapsed);
            return ExitOk;
        }

        // the handler's exception, if any, is already logged by the MapMessaging filters (550 at its fault level,
        // 500 at Error): a 550 business fault is still a failed run for the k8s Job. The span gets what the filter
        // answered ("<Type>: <message>" or the 550 fault JSON), the same text the sidecar would park in a DMQ.
        logger.LogError("Job {Job} failed with status {Status} after {Elapsed}", resource, status, elapsed.Elapsed);
        activity?.SetStatus(ActivityStatusCode.Error, ResponseText(context));
        return ExitJobFailed;
    }

    private static string ResponseText(HttpContext context)
    {
        var body = (MemoryStream)context.Response.Body;
        var text = Encoding.UTF8.GetString(body.GetBuffer(), 0, (int)Math.Min(body.Length, 2000));
        return text.Length > 0 ? text : $"status {context.Response.StatusCode}";
    }

    // The request for the job: POST <url> on the messaging port. MapJob: the request the sidecar would send for the
    // trigger message, the payload as the JSON body, "{}" without one (the body the pipeline's CronJob curl
    // publishes). AddJob: no body, so a handler parameter bound from the body fails the run instead of getting an
    // empty object.
    private static DefaultHttpContext NewJobRequest(IServiceProvider services, JobEndpointMetadata job, CancellationToken cancellationToken)
    {
        var context = new DefaultHttpContext
        {
            RequestServices = services,
            RequestAborted = cancellationToken,
        };

        // the MapMessaging group answers only on the messaging port
        context.Connection.LocalPort = job.Port;
        context.Request.Method = HttpMethods.Post;
        context.Request.Path = job.Url;
        if (job.Body is not null)
        {
            var body = Encoding.UTF8.GetBytes(job.Body);
            context.Request.ContentType = "application/json";
            context.Request.ContentLength = body.Length;
            context.Request.Body = new MemoryStream(body);
            // Minimal API reads a [FromBody] parameter only when the server says the request can have a body
            context.Features.Set<IHttpRequestBodyDetectionFeature>(new RequestWithBody());
        }

        // kept: on a failure its text (the filter's fault answer) becomes the span's error message
        context.Response.Body = new MemoryStream();
        return context;
    }

    // MapMessaging, when --run-job is on the command line: the job runs in RunMessagingAsync, before the app would
    // start. If the app starts anyway, Program.cs still calls app.Run(), which ignores --run-job and would serve
    // forever (a k8s Job hanging until its activeDeadlineSeconds): stop right away and say why.
    internal static void StopOnStartup(WebApplication app)
    {
        app.Lifetime.ApplicationStarted.Register(() =>
        {
            app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(MessagingJobRunner).FullName!)
                .LogCritical("--run-job needs `return await app.RunMessagingAsync();` in place of app.Run() in Program.cs: stopping instead of serving");
            Environment.ExitCode = ExitUsage;
            app.Lifetime.StopApplication();
        });
    }

    private sealed class RequestWithBody : IHttpRequestBodyDetectionFeature
    {
        public bool CanHaveBody => true;
    }
}
