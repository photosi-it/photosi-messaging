using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PhotoSiMessaging.Test;

// What the messaging handlers take from DI is resolved only when a message arrives: MapMessaging checks at startup
// that it is registered, so a forgotten registration stops the pod (or the --run-job) instead of failing messages.
[TestClass]
public class ServiceRegistrationTest
{
    public record Order(string Code);

    public interface IRepository<T>;

    private sealed class Registered;

    private sealed class Forgotten;

    private sealed class OrderValidator : AbstractValidator<Order>;

    private sealed class ForgottenValidator : AbstractValidator<Order>;

    // a handler as services declare them: a static method, not a lambda
    private static class Handlers
    {
        public static void Handle(Order order, [FromServices] Registered registered, [FromServices] Forgotten forgotten)
        {
        }
    }

    private static WebApplication BuildApp(Action<IServiceCollection>? register = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddMessagingClient();
        builder.Services.AddScoped<Registered>();
        builder.Services.AddScoped<OrderValidator>();
        register?.Invoke(builder.Services);
        return builder.Build();
    }

    private static InvalidOperationException MapExpectingFailure(Action<MessagingRouteBuilder> map, Action<IServiceCollection>? register = null)
    {
        var app = BuildApp(register);
        return Assert.ThrowsException<InvalidOperationException>(() => app.MapMessaging(map, consumerTag: "TEST"));
    }

    [TestMethod]
    public void AllRegistered_Maps()
    {
        var app = BuildApp();

        app.MapMessaging(m => m
            .MapRpc("TestDirectory", "Get", ([FromServices] Registered _, [FromServices] IMessagingClient __) => "ok")
            .AddValidator<OrderValidator>()
            .MapJob("TestDirectory", "Cleanup", "0/5 * * * *", ([FromServices] Registered _) => { }), consumerTag: "TEST");
    }

    [TestMethod]
    public void FromServicesNotRegistered_Throws_NamingRouteParameterAndType()
    {
        var error = MapExpectingFailure(m => m.MapPubSub("TestDirectory", "OrderCreated", Handlers.Handle));

        StringAssert.Contains(error.Message, "/api/pubSub/TestDirectory/OrderCreated: parameter forgotten needs PhotoSiMessaging.Test.ServiceRegistrationTest.Forgotten");
        Assert.IsFalse(error.Message.Contains("parameter registered"), error.Message);
        Assert.IsFalse(error.Message.Contains("parameter order"), "the message is bound from the body, not DI: " + error.Message);
    }

    // --run-job runs a MapJob: it never gets to the handler
    [TestMethod]
    public void MapJobServiceNotRegistered_Throws()
    {
        var error = MapExpectingFailure(m =>
            m.MapJob("TestDirectory", "Cleanup", "0/5 * * * *", ([FromServices] Forgotten _) => { }));

        StringAssert.Contains(error.Message, "/api/pubSub/TestDirectory/Cleanup: parameter _ needs");
    }

    [TestMethod]
    public void ValidatorNotRegistered_Throws()
    {
        var error = MapExpectingFailure(m => m.MapRpc("TestDirectory", "Get", (Order o) => "ok").AddValidator<ForgottenValidator>());

        StringAssert.Contains(error.Message, "/api/rpc/TestDirectory/Get: AddValidator needs PhotoSiMessaging.Test.ServiceRegistrationTest.ForgottenValidator");
    }

    // one deploy, the whole list: not one missing registration per attempt
    [TestMethod]
    public void SeveralMissing_ListedTogether()
    {
        var error = MapExpectingFailure(m => m
            .MapRpc("TestDirectory", "Get", ([FromServices] Forgotten _) => "ok").AddValidator<ForgottenValidator>()
            .MapPubSub("TestDirectory", "OrderCreated", Handlers.Handle));

        StringAssert.Contains(error.Message, "3 service(s)");
        StringAssert.Contains(error.Message, "/api/rpc/TestDirectory/Get: parameter _");
        StringAssert.Contains(error.Message, "/api/rpc/TestDirectory/Get: AddValidator");
        StringAssert.Contains(error.Message, "/api/pubSub/TestDirectory/OrderCreated: parameter forgotten");
    }

    // Minimal API resolves these with GetService: missing is null, not an error
    [TestMethod]
    public void OptionalServices_NotRequired()
    {
        var app = BuildApp();

        app.MapMessaging(m => m
            .MapRpc("TestDirectory", "Nullable", ([FromServices] Forgotten? _) => "ok")
            .MapRpc("TestDirectory", "Default", ([FromServices] Forgotten _ = null!) => "ok"), consumerTag: "TEST");
    }

    [TestMethod]
    public void KeyedServices_CheckedWithTheirKey()
    {
        var app = BuildApp(services => services.AddKeyedScoped<Registered>("live"));
        app.MapMessaging(m => m.MapRpc("TestDirectory", "Live", ([FromKeyedServices("live")] Registered _) => "ok"), consumerTag: "TEST");

        var error = MapExpectingFailure(
            m => m.MapRpc("TestDirectory", "Develop", ([FromKeyedServices("develop")] Registered _) => "ok"),
            services => services.AddKeyedScoped<Registered>("live"));
        StringAssert.Contains(error.Message, "parameter _ needs PhotoSiMessaging.Test.ServiceRegistrationTest.Registered with key \"develop\"");
    }

    // open generics registered once cover every closed type; the message spells generics as in C#
    [TestMethod]
    public void GenericServices_ResolvedThroughOpenGenericsAndNamedAsInCSharp()
    {
        var app = BuildApp();
        app.MapMessaging(m => m.MapRpc("TestDirectory", "Logged", ([FromServices] ILogger<Order> _) => "ok"), consumerTag: "TEST");

        var error = MapExpectingFailure(m => m.MapRpc("TestDirectory", "Get", ([FromServices] IRepository<Order> _) => "ok"));
        StringAssert.Contains(error.Message, "needs PhotoSiMessaging.Test.ServiceRegistrationTest.IRepository<PhotoSiMessaging.Test.ServiceRegistrationTest.Order>");
    }
}
