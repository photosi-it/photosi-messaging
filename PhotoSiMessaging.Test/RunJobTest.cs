using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PhotoSiMessaging.Exceptions;

namespace PhotoSiMessaging.Test;

// `--run-job <name>` runs a job in-process on the app built by Program.cs, never started: DI scope, cancellation, exit
// codes and the root span of a run. What AddJob registers is in AddJobTest.
[TestClass]
public class RunJobTest
{
    private sealed class Calls
    {
        public List<string> Items { get; } = [];
    }

    // stands in for a DbContext: one per run, disposed when the run ends
    private sealed class ScopedProbe(Calls calls) : IDisposable
    {
        public void Dispose() => calls.Items.Add("disposed");
    }

    private static (WebApplication App, Calls Calls) BuildApp(Action<MessagingRouteBuilder> map)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddMessagingClient();
        builder.Services.AddSingleton<Calls>();
        builder.Services.AddScoped<ScopedProbe>();
        var app = builder.Build();
        MessagingEndpoints.MapMessaging(app, map, MessagingEndpoints.DefaultPort, ["app.dll", "--run-job", "any"]);
        return (app, app.Services.GetRequiredService<Calls>());
    }

    private static Task<int> Run(WebApplication app, string jobName, CancellationToken cancellationToken = default) =>
        MessagingJobRunner.RunJobAsync(app, jobName, cancellationToken);

    [TestMethod]
    public async Task RunJob_InvokesHandlerWithServicesFromAScope_ReturnsZero()
    {
        var (app, calls) = BuildApp(m =>
            m.AddJob("cleanup", (Calls c, ScopedProbe _) => c.Items.Add("ran")));

        var exitCode = await Run(app, "cleanup");

        Assert.AreEqual(MessagingJobRunner.ExitOk, exitCode);
        CollectionAssert.AreEqual(new[] { "ran", "disposed" }, calls.Items);
    }

    [TestMethod]
    public async Task RunJob_HandlerCrash_ReturnsOne()
    {
        var (app, _) = BuildApp(m =>
            m.AddJob("cleanup", () => { throw new InvalidOperationException("boom"); }));

        Assert.AreEqual(MessagingJobRunner.ExitJobFailed, await Run(app, "cleanup"));
    }

    // SIGTERM / Ctrl+C cancel the token the handler receives
    [TestMethod]
    public async Task RunJob_Cancelled_ReturnsOne()
    {
        var (app, _) = BuildApp(m =>
            m.AddJob("slow", (CancellationToken ct) => Task.Delay(Timeout.Infinite, ct)));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        var run = Run(app, "slow", cancellation.Token);

        Assert.AreSame(run, await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(10))), "the job ignored the cancellation");
        Assert.AreEqual(MessagingJobRunner.ExitJobFailed, await run);
    }

    // only AddJob jobs are runnable: a plain subscriber with that name is not a job
    [DataTestMethod]
    [DataRow("missing")]
    [DataRow("notify")]
    [DataRow("")]
    public async Task RunJob_NotAJob_ReturnsTwoWithoutRunningAnything(string jobName)
    {
        var (app, calls) = BuildApp(m =>
        {
            m.AddJob("cleanup", (Calls c) => c.Items.Add("job"));
            m.AddPubSub("notify", (Calls c) => c.Items.Add("subscriber"));
        });

        Assert.AreEqual(MessagingJobRunner.ExitUsage, await Run(app, jobName));
        Assert.AreEqual(0, calls.Items.Count);
    }

    // the run's root span: current inside the handler, so the handler's auto-instrumented spans (queries,
    // publishes) become its children instead of traces of their own
    [TestMethod]
    public async Task RunJob_OpensRootActivity_CurrentInsideTheHandler()
    {
        using var captured = new CapturedActivities("traced");
        string? currentInHandler = null;
        var (app, _) = BuildApp(m =>
            m.AddJob("traced", () => { currentInHandler = Activity.Current?.Source.Name; }));

        Assert.AreEqual(MessagingJobRunner.ExitOk, await Run(app, "traced"));

        var activity = captured.Single();
        Assert.AreEqual("PhotoSiMessaging", currentInHandler);
        Assert.AreEqual("messaging.job", activity.GetTagItem("operation.name"));
        Assert.AreEqual("traced", activity.GetTagItem("resource.name"));
        Assert.AreEqual(200, activity.GetTagItem("messaging.job.status"));
        Assert.AreEqual(ActivityStatusCode.Unset, activity.Status);
    }

    // a failed run marks the span with what the MapMessaging filter answered: "<Type>: <message>" for a crash...
    [TestMethod]
    public async Task RunJob_HandlerCrash_MarksTheActivityWithTheExceptionText()
    {
        using var captured = new CapturedActivities("traced-crash");
        var (app, _) = BuildApp(m =>
            m.AddJob("traced-crash", () => { throw new InvalidOperationException("boom"); }));

        Assert.AreEqual(MessagingJobRunner.ExitJobFailed, await Run(app, "traced-crash"));

        var activity = captured.Single();
        Assert.AreEqual(ActivityStatusCode.Error, activity.Status);
        Assert.AreEqual("InvalidOperationException: boom", activity.StatusDescription);
        Assert.AreEqual(500, activity.GetTagItem("messaging.job.status"));
    }

    // ...and the fault JSON for a 550
    [TestMethod]
    public async Task RunJob_HandlerFault_MarksTheActivityWithTheFault()
    {
        using var captured = new CapturedActivities("traced-fault");
        var (app, _) = BuildApp(m =>
            m.AddJob("traced-fault", () => { throw new ObjectNotFoundException("nothing to clean"); }));

        Assert.AreEqual(MessagingJobRunner.ExitJobFailed, await Run(app, "traced-fault"));

        var activity = captured.Single();
        Assert.AreEqual(ActivityStatusCode.Error, activity.Status);
        StringAssert.Contains(activity.StatusDescription, "\"ExceptionCode\":\"OBJECT_NOT_FOUND\"");
    }

    [DataTestMethod]
    [DataRow(new[] { "app.dll", "--run-job", "Cleanup" }, "Cleanup")]
    [DataRow(new[] { "app.dll", "--run-job=Cleanup" }, "Cleanup")]
    [DataRow(new[] { "app.dll", "--urls", "http://*:80", "--run-job", "Cleanup" }, "Cleanup")]
    [DataRow(new[] { "app.dll", "--run-job" }, "")]
    [DataRow(new[] { "app.dll" }, null)]
    [DataRow(new[] { "app.dll", "--run-jobs", "Cleanup" }, null)]
    public void GetRunJobName_ParsesBothForms(string[] args, string? expected)
    {
        Assert.AreEqual(expected, MessagingJobRunner.GetRunJobName(args));
    }

    // --run-job reaching a started app means Program.cs is still on app.Run(): stop instead of serving forever
    [TestMethod]
    public async Task StopOnStartup_StopsTheStartedAppWithExitCodeTwo()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<IServer, NoServer>();
        var app = builder.Build();
        MessagingJobRunner.StopOnStartup(app);

        try
        {
            await app.StartAsync();

            Assert.IsTrue(app.Lifetime.ApplicationStopping.IsCancellationRequested, "the app kept running");
            Assert.AreEqual(MessagingJobRunner.ExitUsage, Environment.ExitCode);
        }
        finally
        {
            Environment.ExitCode = 0;
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    // what a tracer would see: the PhotoSiMessaging activities of one job, once stopped
    private sealed class CapturedActivities : IDisposable
    {
        private readonly ActivityListener _listener;
        private readonly ConcurrentQueue<Activity> _stopped = new();

        public CapturedActivities(string jobName)
        {
            _listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == "PhotoSiMessaging",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = activity =>
                {
                    if ((string?)activity.GetTagItem("messaging.job.name") == jobName)
                    {
                        _stopped.Enqueue(activity);
                    }
                },
            };
            ActivitySource.AddActivityListener(_listener);
        }

        public Activity Single() => _stopped.Single();

        public void Dispose() => _listener.Dispose();
    }

    private sealed class NoServer : IServer
    {
        public IFeatureCollection Features { get; } = new FeatureCollection();

        public Task StartAsync<TContext>(IHttpApplication<TContext> application, CancellationToken cancellationToken)
            where TContext : notnull => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public void Dispose()
        {
        }
    }
}
