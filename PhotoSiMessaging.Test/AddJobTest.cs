using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PhotoSiMessaging.Exceptions;

namespace PhotoSiMessaging.Test;

// AddJob, the job of the new flow: the service never exposes it. Only a --run-job process maps it, on /_job/<name>,
// and runs it like a message (same scope, binding and 550/500 fault mapping), without a body.
[TestClass]
public class AddJobTest
{
    private static readonly string[] ServerArgs = ["app.dll"];

    public record Order(string Code);

    private sealed class Calls
    {
        public List<string> Items { get; } = [];
    }

    private sealed class Forgotten;

    private sealed class OrderValidator : AbstractValidator<Order>;

    private static string[] RunJobArgs(string name) => ["app.dll", "--run-job", name];

    private static WebApplication BuildApp()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddMessagingClient();
        builder.Services.AddSingleton<Calls>();
        return builder.Build();
    }

    private static (WebApplication App, Calls Calls) Map(Action<MessagingRouteBuilder> map, IReadOnlyList<string> args)
    {
        var app = BuildApp();
        MessagingEndpoints.MapMessaging(app, map, "TEST", MessagingEndpoints.DefaultPort, args);
        return (app, app.Services.GetRequiredService<Calls>());
    }

    private static Task<int> Run(WebApplication app, string jobName) =>
        MessagingJobRunner.RunJobAsync(app, jobName, CancellationToken.None);

    private static List<string> Routes(WebApplication app) =>
        ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Select(endpoint => "/" + (endpoint.RoutePattern.RawText ?? "").TrimStart('/'))
            .ToList();

    private static MessagingRouteBuilder NewBuilder() =>
        new(WebApplication.CreateBuilder().Build().MapGroup(""), "TEST");

    // the service never exposes a job: no route on the messaging port, no /_init entry
    [TestMethod]
    public void ServerProcess_MapsNoJobRoute()
    {
        var (app, _) = Map(m => m
            .MapPubSub("TestDirectory", "Notify", () => { })
            .AddJob("cleanup", (Calls c) => c.Items.Add("job")), ServerArgs);

        var routes = Routes(app);

        CollectionAssert.Contains(routes, "/api/pubSub/TestDirectory/Notify");
        Assert.IsFalse(routes.Any(route => route.Contains("cleanup")), string.Join(", ", routes));
    }

    // what the CronJob's pod does: --run-job <name> runs the handler and exits 0
    [TestMethod]
    public async Task RunJob_RunsTheHandler_ReturnsZero()
    {
        var (app, calls) = Map(m => m.AddJob("cleanup", (Calls c) => c.Items.Add("ran")), RunJobArgs("cleanup"));

        Assert.AreEqual(MessagingJobRunner.ExitOk, await Run(app, "cleanup"));
        CollectionAssert.AreEqual(new[] { "ran" }, calls.Items);
        CollectionAssert.Contains(Routes(app), "/_job/cleanup");
    }

    // the job started by a message: a subscriber with the same name and handler has another route, so no ambiguity
    [TestMethod]
    public async Task RunJob_SubscriberWithTheSameName_RunsTheJob()
    {
        var (app, calls) = Map(m => m
            .MapPubSub("TestDirectory", "cleanup", (Calls c) => c.Items.Add("subscriber"))
            .AddJob("cleanup", (Calls c) => c.Items.Add("job")), RunJobArgs("cleanup"));

        Assert.AreEqual(MessagingJobRunner.ExitOk, await Run(app, "cleanup"));
        CollectionAssert.AreEqual(new[] { "job" }, calls.Items);
    }

    // no payload: a handler parameter bound from the body fails the run, and the handler is never called
    [TestMethod]
    public async Task RunJob_HandlerTakingABody_ReturnsOneWithoutCallingIt()
    {
        var (app, calls) = Map(m => m.AddJob("cleanup", (Order order, Calls c) => c.Items.Add(order.Code)), RunJobArgs("cleanup"));

        Assert.AreEqual(MessagingJobRunner.ExitJobFailed, await Run(app, "cleanup"));
        Assert.AreEqual(0, calls.Items.Count);
    }

    // the messaging group's fault mapping applies: a 550 business fault is a failed run
    [TestMethod]
    public async Task RunJob_HandlerBaseException_ReturnsOne()
    {
        var (app, _) = Map(m => m.AddJob("cleanup", () => { throw new ObjectNotFoundException("nothing to clean"); }), RunJobArgs("cleanup"));

        Assert.AreEqual(MessagingJobRunner.ExitJobFailed, await Run(app, "cleanup"));
    }

    // a MapJob and an AddJob job side by side: --run-job finds each by its own name
    [TestMethod]
    public async Task RunJob_MapJobAndAddJob_RunsTheOneNamed()
    {
        var (app, calls) = Map(m => m
            .MapJob("TestDirectory", "Legacy", "0/5 * * * *", (Calls c) => c.Items.Add("legacy"))
            .AddJob("cleanup", (Calls c) => c.Items.Add("cleanup")), RunJobArgs("Legacy"));

        Assert.AreEqual(MessagingJobRunner.ExitOk, await Run(app, "Legacy"));
        Assert.AreEqual(MessagingJobRunner.ExitOk, await Run(app, "cleanup"));
        CollectionAssert.AreEqual(new[] { "legacy", "cleanup" }, calls.Items);
    }

    [TestMethod]
    public async Task RunJob_UnknownName_ReturnsTwo()
    {
        var (app, calls) = Map(m => m.AddJob("cleanup", (Calls c) => c.Items.Add("ran")), RunJobArgs("missing"));

        Assert.AreEqual(MessagingJobRunner.ExitUsage, await Run(app, "missing"));
        Assert.AreEqual(0, calls.Items.Count);
    }

    // a job's DI services are checked in the service too, where it has no route: the CronJob's pod builds the same container
    [TestMethod]
    public void ServerProcess_UnregisteredServiceOfAJob_Throws()
    {
        var app = BuildApp();

        var exception = Assert.ThrowsException<InvalidOperationException>(() =>
            MessagingEndpoints.MapMessaging(app, m => m.AddJob("cleanup", ([FromServices] Forgotten _) => { }), "TEST", MessagingEndpoints.DefaultPort, ServerArgs));

        StringAssert.Contains(exception.Message, "/_job/cleanup");
    }

    // the names of `jobs` in deployment.yml
    [DataTestMethod]
    [DataRow("Cleanup")]
    [DataRow("1cleanup")]
    [DataRow("clean_up")]
    [DataRow("cleanup\n")]
    [DataRow("")]
    public void AddJob_InvalidName_Throws(string name)
    {
        Assert.ThrowsException<ArgumentException>(() => NewBuilder().AddJob(name, () => { }));
    }

    [TestMethod]
    public void AddJob_Twice_Throws()
    {
        var builder = NewBuilder().AddJob("cleanup", () => { });

        Assert.ThrowsException<ArgumentException>(() => builder.AddJob("cleanup", () => { }));
    }

    // a job has no message to validate
    [TestMethod]
    public void AddValidator_AfterAddJob_Throws()
    {
        var builder = NewBuilder().AddJob("cleanup", () => { });

        Assert.ThrowsException<InvalidOperationException>(() => builder.AddValidator<OrderValidator>());
    }
}
