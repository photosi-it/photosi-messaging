using System.Net;
using System.Net.Sockets;
using System.Text;
using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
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

    public record GiftOrder(ushort Value, string Note) : Order(Value);

    public record Customer(string Name);

    public record struct Point(int X);

    private sealed class Forgotten;

    private sealed class OrderValidator : AbstractValidator<Order>
    {
        public OrderValidator()
        {
            RuleFor(order => order.Value).GreaterThan((ushort)0);
        }
    }

    private sealed class GiftOrderValidator : AbstractValidator<GiftOrder>;

    private sealed class PointValidator : AbstractValidator<Point>;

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
    [DataRow("rpc", "get-timestamp", "/rpc/get-timestamp")]
    [DataRow("pubsub", "log-timestamp", "/pubsub/log-timestamp")]
    public void EndpointUrl_IsTheRouteContract(string type, string name, string expected)
    {
        Assert.AreEqual(expected, MessagingEndpoints.EndpointUrl(type, name));
    }

    [TestMethod]
    public async Task Endpoints_AnswerOnTheirRoute()
    {
        await WithApp(m =>
        {
            m.AddRpc("get-order", (Order order) => new { order.Value });
            m.AddPubSub("order-created", (Order _) => { });
        }, async client =>
        {
            var reply = await client.PostAsync("/rpc/get-order", Json("""{"value":5}"""));
            Assert.AreEqual(HttpStatusCode.OK, reply.StatusCode);
            Assert.AreEqual("""{"value":5}""", await reply.Content.ReadAsStringAsync());

            Assert.AreEqual(HttpStatusCode.OK, (await client.PostAsync("/pubsub/order-created", Json("""{"value":5}"""))).StatusCode);
        });
    }

    // guards the /_init contract read by sidecarmq: names only, grouped by type, each list sorted; an rpc and a pubSub
    // with the same name are listed once each; jobs are not served, so not listed
    [TestMethod]
    public async Task Init_ListsTheNamesByType()
    {
        await WithApp(m =>
        {
            m.AddRpc("get-order", () => "ok");
            m.AddPubSub("order-created", () => { });
            m.AddRpc("cancel-order", () => "ok");
            m.AddPubSub("cleanup", () => { });
            m.AddRpc("cleanup", () => "ok");
            m.AddJob("nightly", () => { });
        }, async client =>
        {
            Assert.AreEqual(
                """{"rpc":["cancel-order","cleanup","get-order"],"pubsub":["cleanup","order-created"]}""",
                await client.GetStringAsync("/_init"));
        });
    }

    // the JSON names are the contract: a service that changes its JSON options does not change them
    [TestMethod]
    public async Task Init_IgnoresTheServiceJsonNamingPolicy()
    {
        await WithApp(
            m => m.AddRpc("get-order", () => "ok"),
            async client => Assert.AreEqual("""{"rpc":["get-order"],"pubsub":[]}""", await client.GetStringAsync("/_init")),
            builder => builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.PropertyNamingPolicy = null));
    }

    // both lists are always there, the empty one too: a pubSub-only service (an rpc-only one in the test above).
    // Whether the empty list is right is up to messaging.yaml, which the sidecar compares it with
    [TestMethod]
    public async Task Init_ListsBothTypesEvenWhenOneIsEmpty()
    {
        await WithApp(
            m => m.AddPubSub("order-created", () => { }),
            async client => Assert.AreEqual("""{"rpc":[],"pubsub":["order-created"]}""", await client.GetStringAsync("/_init")));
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
    [DataRow("/rpc/get-order", """{"value":-1}""", "INVALID_MESSAGE")]
    [DataRow("/pubsub/order-created", """{"value":-1}""", "INVALID_MESSAGE")]
    [DataRow("/rpc/get-order", """{"value":0}""", "INVALID_MESSAGE")]
    [DataRow("/pubsub/order-created", """{"value":0}""", "INVALID_MESSAGE")]
    [DataRow("/rpc/get-order", """{"value":5}""", "OBJECT_NOT_FOUND")]
    [DataRow("/pubsub/order-created", """{"value":5}""", "OBJECT_NOT_FOUND")]
    public async Task Faults_Return550WithTheirCode(string url, string body, string code)
    {
        await WithApp(m =>
        {
            m.AddRpc("get-order", (Order _) => { throw new ObjectNotFoundException("not found"); }).AddValidator<OrderValidator>();
            m.AddPubSub("order-created", (Order _) => { throw new ObjectNotFoundException("not found"); }).AddValidator<OrderValidator>();
        }, async client =>
        {
            var response = await client.PostAsync(url, Json(body));

            Assert.AreEqual(550, (int)response.StatusCode);
            StringAssert.Contains(await response.Content.ReadAsStringAsync(), $"\"ExceptionCode\":\"{code}\"");
        });
    }

    // the validator belongs to the endpoint it is called on, not to the last one added
    [TestMethod]
    public async Task AddValidator_AppliesToItsOwnEndpoint()
    {
        await WithApp(m =>
        {
            var getOrder = m.AddRpc("get-order", (Order _) => "ok");
            m.AddPubSub("order-created", (Order _) => { });
            getOrder.AddValidator<OrderValidator>();
        }, async client =>
        {
            Assert.AreEqual(550, (int)(await client.PostAsync("/rpc/get-order", Json("""{"value":0}"""))).StatusCode);
            Assert.AreEqual(HttpStatusCode.OK, (await client.PostAsync("/pubsub/order-created", Json("""{"value":0}"""))).StatusCode);
        });
    }

    // it would never run: the filter finds no argument to validate and lets every message through
    [TestMethod]
    public void AddValidator_OfAMessageTheHandlerDoesNotTake_Throws()
    {
        var error = Assert.ThrowsException<InvalidOperationException>(() =>
            NewBuilder().AddRpc("get-customer", (Customer _) => "ok").AddValidator<OrderValidator>());

        StringAssert.Contains(error.Message, "/rpc/get-customer: AddValidator<PhotoSiMessaging.Test.AddEndpointTest.OrderValidator> validates PhotoSiMessaging.Test.AddEndpointTest.Order,");
        Assert.ThrowsException<InvalidOperationException>(() => NewBuilder().AddPubSub("order-created", () => { }).AddValidator<OrderValidator>());
    }

    // whatever may match when a message arrives is accepted
    [TestMethod]
    public void AddValidator_OfARelatedType_IsAccepted()
    {
        NewBuilder().AddRpc("same", (Order _) => "ok").AddValidator<IValidator<Order>>();
        NewBuilder().AddRpc("validator-of-the-base", (GiftOrder _) => "ok").AddValidator<OrderValidator>();
        NewBuilder().AddRpc("handler-of-the-base", (Order _) => "ok").AddValidator<GiftOrderValidator>();
        NewBuilder().AddRpc("nullable-struct", (Point? _) => "ok").AddValidator<PointValidator>();
        NewBuilder().AddRpc("untyped", () => "ok").AddValidator<IValidator>();
    }

    // ASP.NET's own extensions work on one endpoint, and what a filter throws gets the group's fault mapping
    [TestMethod]
    public async Task EndpointFilter_AppliesToItsOwnEndpoint_InsideTheFaultMapping()
    {
        await WithApp(m =>
        {
            m.AddRpc("get-order", () => "ok").AddEndpointFilter((_, _) => throw new ObjectNotFoundException("from the filter"));
            m.AddRpc("cancel-order", () => "ok");
        }, async client =>
        {
            var filtered = await client.PostAsync("/rpc/get-order", null);
            Assert.AreEqual(550, (int)filtered.StatusCode);
            StringAssert.Contains(await filtered.Content.ReadAsStringAsync(), "from the filter");

            Assert.AreEqual(HttpStatusCode.OK, (await client.PostAsync("/rpc/cancel-order", null)).StatusCode);
        });
    }

    [TestMethod]
    public void UnregisteredService_Throws_NamingTheRoute()
    {
        var error = Assert.ThrowsException<InvalidOperationException>(() => BuildApp().MapMessaging(m =>
        {
            m.AddRpc("get-order", ([FromServices] Forgotten _) => "ok");
            m.AddPubSub("order-created", ([FromServices] Forgotten _) => { });
        }));

        StringAssert.Contains(error.Message, "/rpc/get-order: parameter _ needs");
        StringAssert.Contains(error.Message, "/pubsub/order-created: parameter _ needs");
    }

    [DataTestMethod]
    [DataRow("GetOrder")]
    [DataRow("getOrder")]
    [DataRow("1get")]
    [DataRow("get_order")]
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

    // one route per name
    [TestMethod]
    public void SameName_Throws()
    {
        var builder = NewBuilder();
        builder.AddRpc("get-order", () => "ok");
        builder.AddPubSub("order", () => { });

        Assert.ThrowsException<ArgumentException>(() => builder.AddRpc("get-order", () => "ok"));
        Assert.ThrowsException<ArgumentException>(() => builder.AddPubSub("order", () => { }));
    }

    // an rpc, a pubSub and a job may share a name: three different routes
    [TestMethod]
    public void SameNameAcrossTypes_IsAllowed()
    {
        var builder = NewBuilder();
        builder.AddRpc("cleanup", () => "ok");
        builder.AddPubSub("cleanup", () => { });
        builder.AddJob("cleanup", () => { });

        CollectionAssert.AreEqual(new[] { "/rpc/cleanup", "/pubsub/cleanup" }, builder.Endpoints.Select(endpoint => endpoint.Url).ToList());
    }
}
