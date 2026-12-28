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
        return Assert.ThrowsException<InvalidOperationException>(() => app.MapMessaging(map));
    }

    [TestMethod]
    public void AllRegistered_Maps()
    {
        var app = BuildApp();

        app.MapMessaging(m =>
        {
            m.AddRpc("get", (Order _, [FromServices] Registered _, [FromServices] IMessagingClient _) => "ok").AddValidator<OrderValidator>();
            m.AddJob("cleanup", ([FromServices] Registered _) => { });
        });
    }

    [TestMethod]
    public void FromServicesNotRegistered_Throws_NamingRouteParameterAndType()
    {
        var error = MapExpectingFailure(m => m.AddPubSub("order-created", Handlers.Handle));

        StringAssert.Contains(error.Message, "/pubsub/order-created: parameter forgotten needs PhotoSiMessaging.Test.ServiceRegistrationTest.Forgotten");
        Assert.IsFalse(error.Message.Contains("parameter registered"), error.Message);
        Assert.IsFalse(error.Message.Contains("parameter order"), "the message is bound from the body, not DI: " + error.Message);
    }

    // checked in the service too, where the job has no route: a --run-job would never get to the handler
    [TestMethod]
    public void AddJobServiceNotRegistered_Throws()
    {
        var error = MapExpectingFailure(m =>
            m.AddJob("cleanup", ([FromServices] Forgotten _) => { }));

        StringAssert.Contains(error.Message, "/_job/cleanup: parameter _ needs");
    }

    [TestMethod]
    public void ValidatorNotRegistered_Throws()
    {
        var error = MapExpectingFailure(m => m.AddRpc("get", (Order o) => "ok").AddValidator<ForgottenValidator>());

        StringAssert.Contains(error.Message, "/rpc/get: AddValidator needs PhotoSiMessaging.Test.ServiceRegistrationTest.ForgottenValidator");
    }

    // one deploy, the whole list: not one missing registration per attempt
    [TestMethod]
    public void SeveralMissing_ListedTogether()
    {
        var error = MapExpectingFailure(m =>
        {
            m.AddRpc("get", (Order _, [FromServices] Forgotten _) => "ok").AddValidator<ForgottenValidator>();
            m.AddPubSub("order-created", Handlers.Handle);
        });

        StringAssert.Contains(error.Message, "3 service(s)");
        StringAssert.Contains(error.Message, "/rpc/get: parameter _");
        StringAssert.Contains(error.Message, "/rpc/get: AddValidator");
        StringAssert.Contains(error.Message, "/pubsub/order-created: parameter forgotten");
    }

    // Minimal API resolves these with GetService: missing is null, not an error
    [TestMethod]
    public void OptionalServices_NotRequired()
    {
        var app = BuildApp();

        app.MapMessaging(m =>
        {
            m.AddRpc("nullable", ([FromServices] Forgotten? _) => "ok");
            m.AddRpc("default", ([FromServices] Forgotten _ = null!) => "ok");
        });
    }

    [TestMethod]
    public void KeyedServices_CheckedWithTheirKey()
    {
        var app = BuildApp(services => services.AddKeyedScoped<Registered>("live"));
        app.MapMessaging(m => m.AddRpc("live", ([FromKeyedServices("live")] Registered _) => "ok"));

        var error = MapExpectingFailure(
            m => m.AddRpc("develop", ([FromKeyedServices("develop")] Registered _) => "ok"),
            services => services.AddKeyedScoped<Registered>("live"));
        StringAssert.Contains(error.Message, "parameter _ needs PhotoSiMessaging.Test.ServiceRegistrationTest.Registered with key \"develop\"");
    }

    // open generics registered once cover every closed type; the message spells generics as in C#
    [TestMethod]
    public void GenericServices_ResolvedThroughOpenGenericsAndNamedAsInCSharp()
    {
        var app = BuildApp();
        app.MapMessaging(m => m.AddRpc("logged", ([FromServices] ILogger<Order> _) => "ok"));

        var error = MapExpectingFailure(m => m.AddRpc("get", ([FromServices] IRepository<Order> _) => "ok"));
        StringAssert.Contains(error.Message, "needs PhotoSiMessaging.Test.ServiceRegistrationTest.IRepository<PhotoSiMessaging.Test.ServiceRegistrationTest.Order>");
    }
}
