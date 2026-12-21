using System.Net;
using System.Net.Sockets;
using System.Text;
using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PhotoSiMessaging.Exceptions;

namespace PhotoSiMessaging.Test;

// AddRpc/AddPubSub: endpoints registered by the name deployment.yml gives them. Real Kestrel, as in MalformedBodyFaultTest: the group answers only on the messaging port.
[TestClass]
public class AddEndpointTest
{
    public record Order(ushort Value);

    private sealed class Forgotten;

    private sealed class OrderValidator : AbstractValidator<Order>
    {
        public OrderValidator()
        {
            RuleFor(order => order.Value).GreaterThan((ushort)0);
        }
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static WebApplication BuildApp(Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddMessagingClient();
        builder.Services.AddSingleton<OrderValidator>();
        configure?.Invoke(builder);
        return builder.Build();
    }

    private static async Task WithApp(Action<MessagingRouteBuilder> map, Func<HttpClient, Task> test, Action<WebApplicationBuilder>? configure = null)
    {
        var port = FreePort();
        await using var app = BuildApp(configure);
        app.MapMessaging(map, port: port);
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        await test(client);
        await app.StopAsync();
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    private static MessagingRouteBuilder NewBuilder() =>
        new(WebApplication.CreateBuilder().Build().MapGroup(""));

    // CONTRACT: the sidecar derives these urls from the names in messaging.yaml (Naming.Route in the generator)
    [DataTestMethod]
    [DataRow("rpc", "GetTimestamp", "/rpc/gettimestamp")]
    [DataRow("rpc", "get-timestamp", "/rpc/get-timestamp")]
    [DataRow("pubsub", "log-timestamp", "/pubsub/log-timestamp")]
    public void EndpointUrl_IsTheRouteContract(string type, string name, string expected)
    {
        Assert.AreEqual(expected, MessagingEndpoints.EndpointUrl(type, name));
    }

    [TestMethod]
    public async Task Endpoints_AnswerOnTheirLowercaseRoute()
    {
        await WithApp(m => m
            .AddRpc("GetOrder", (Order order) => new { order.Value })
            .AddPubSub("order-created", (Order _) => { }), async client =>
        {
            var reply = await client.PostAsync("/rpc/getorder", Json("""{"value":5}"""));
            Assert.AreEqual(HttpStatusCode.OK, reply.StatusCode);
            Assert.AreEqual("""{"value":5}""", await reply.Content.ReadAsStringAsync());

            Assert.AreEqual(HttpStatusCode.OK, (await client.PostAsync("/pubsub/order-created", Json("""{"value":5}"""))).StatusCode);
        });
    }

    // guards the /_init contract read by sidecarmq: names only, grouped by type, each list sorted ignoring case; an rpc
    // and a pubSub with the same name are listed once each; jobs are not served, so not listed
    [TestMethod]
    public async Task Init_ListsTheNamesByType()
    {
        await WithApp(m => m
            .AddRpc("GetOrder", () => "ok")
            .AddPubSub("order-created", () => { })
            .AddRpc("cancel-order", () => "ok")
            .AddPubSub("cleanup", () => { })
            .AddRpc("cleanup", () => "ok")
            .AddJob("nightly", () => { }), async client =>
        {
            Assert.AreEqual(
                """{"rpc":["cancel-order","cleanup","GetOrder"],"pubsub":["cleanup","order-created"]}""",
                await client.GetStringAsync("/_init"));
        });
    }

    // the JSON names are the contract: a service that changes its JSON options does not change them
    [TestMethod]
    public async Task Init_IgnoresTheServiceJsonNamingPolicy()
    {
        await WithApp(
            m => m.AddRpc("GetOrder", () => "ok"),
            async client => Assert.AreEqual("""{"rpc":["GetOrder"],"pubsub":[]}""", await client.GetStringAsync("/_init")),
            builder => builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.PropertyNamingPolicy = null));
    }

    // one queue may carry several topics: the handler tells them apart from the header
    [TestMethod]
    public async Task PubSub_HandlerReadsTheTopicHeader()
    {
        string? topic = null;
        await WithApp(m => m.AddPubSub("order-created", ([FromHeader(Name = "X-Photosi-Topic")] string source) => { topic = source; }), async client =>
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/pubsub/order-created") { Content = Json("{}") };
            request.Headers.Add("X-Photosi-Topic", "PhotosiMessage.TestDirectory:Message.OrderCreated");
            (await client.SendAsync(request)).EnsureSuccessStatusCode();
        });

        Assert.AreEqual("PhotosiMessage.TestDirectory:Message.OrderCreated", topic);
    }

    // rpc and pubSub alike: malformed body, validator, handler fault
    [DataTestMethod]
    [DataRow("/rpc/getorder", """{"value":-1}""", "INVALID_MESSAGE")]
    [DataRow("/pubsub/order-created", """{"value":-1}""", "INVALID_MESSAGE")]
    [DataRow("/rpc/getorder", """{"value":0}""", "INVALID_MESSAGE")]
    [DataRow("/pubsub/order-created", """{"value":0}""", "INVALID_MESSAGE")]
    [DataRow("/rpc/getorder", """{"value":5}""", "OBJECT_NOT_FOUND")]
    [DataRow("/pubsub/order-created", """{"value":5}""", "OBJECT_NOT_FOUND")]
    public async Task Faults_Return550WithTheirCode(string url, string body, string code)
    {
        await WithApp(m => m
            .AddRpc("GetOrder", (Order _) => { throw new ObjectNotFoundException("not found"); }).AddValidator<OrderValidator>()
            .AddPubSub("order-created", (Order _) => { throw new ObjectNotFoundException("not found"); }).AddValidator<OrderValidator>(), async client =>
        {
            var response = await client.PostAsync(url, Json(body));

            Assert.AreEqual(550, (int)response.StatusCode);
            StringAssert.Contains(await response.Content.ReadAsStringAsync(), $"\"ExceptionCode\":\"{code}\"");
        });
    }

    [TestMethod]
    public void UnregisteredService_Throws_NamingTheRoute()
    {
        var error = Assert.ThrowsException<InvalidOperationException>(() => BuildApp().MapMessaging(m => m
            .AddRpc("GetOrder", ([FromServices] Forgotten _) => "ok")
            .AddPubSub("order-created", ([FromServices] Forgotten _) => { })));

        StringAssert.Contains(error.Message, "/rpc/getorder: parameter _ needs");
        StringAssert.Contains(error.Message, "/pubsub/order-created: parameter _ needs");
    }

    [DataTestMethod]
    [DataRow("1Get")]
    [DataRow("Get_Order")]
    [DataRow("GadgetDirectory/Get")]
    [DataRow("Order.Gadget")]
    [DataRow("Get\n")]
    [DataRow("")]
    public void AddRpc_InvalidName_Throws(string name)
    {
        Assert.ThrowsException<ArgumentException>(() => NewBuilder().AddRpc(name, () => "ok"));
    }

    [DataTestMethod]
    [DataRow("OrderCreated")]
    [DataRow("1order")]
    [DataRow("order_created")]
    [DataRow("order.gadget")]
    [DataRow("order\n")]
    [DataRow("")]
    public void AddPubSub_InvalidName_Throws(string name)
    {
        Assert.ThrowsException<ArgumentException>(() => NewBuilder().AddPubSub(name, () => { }));
    }

    // the routes are lowercase: names differing only in case would be the same route
    [TestMethod]
    public void SameNameIgnoringCase_Throws()
    {
        Assert.ThrowsException<ArgumentException>(() => NewBuilder().AddRpc("GetOrder", () => "ok").AddRpc("getorder", () => "ok"));
        Assert.ThrowsException<ArgumentException>(() => NewBuilder().AddPubSub("order", () => { }).AddPubSub("order", () => { }));
    }

    // an rpc, a pubSub and a job may share a name: three different routes
    [TestMethod]
    public void SameNameAcrossTypes_IsAllowed()
    {
        var builder = NewBuilder().AddRpc("cleanup", () => "ok").AddPubSub("cleanup", () => { }).AddJob("cleanup", () => { });

        CollectionAssert.AreEqual(new[] { "/rpc/cleanup", "/pubsub/cleanup" }, builder.Endpoints.Select(endpoint => endpoint.Url).ToList());
    }
}
