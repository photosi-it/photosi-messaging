using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PhotoSiMessaging;
using PhotoSiMessaging.Exceptions;

namespace PhotoSiMessaging.Test;

[TestClass]
public class MessagingEndpointsTest
{
    // The 550 fault MUST come out in PascalCase: sls-messaging (C#) and sls-messaging-python
    // deserialize case-sensitively on ExceptionCode/ExceptionMessage/ExceptionDetail.
    [TestMethod]
    public void SerializeFault_EmitsPascalCaseFields()
    {
        var body = MessagingEndpoints.SerializeFault(new ObjectNotFoundException("cart 42 not found"));

        StringAssert.Contains(body, "\"ExceptionCode\":\"OBJECT_NOT_FOUND\"");
        StringAssert.Contains(body, "\"ExceptionMessage\":\"cart 42 not found\"");
        Assert.IsFalse(body.Contains("\"exceptionCode\""), "fault serialized camelCase: sls-messaging can't decode it");
    }

    [TestMethod]
    public void SerializeFault_ComplexDetail_SerializedAsJsonNotTypeName()
    {
        var ex = new ValidationException("bad cart") { Detail = new { Id = 42 } };

        var body = MessagingEndpoints.SerializeFault(ex);

        // round-trip: the decoded detail is the object's JSON, not the type name
        var fault = System.Text.Json.JsonSerializer.Deserialize<Exceptions.ResponseException>(body);
        Assert.AreEqual("""{"Id":42}""", fault!.ExceptionDetail);
    }

    [DataTestMethod]
    [DataRow(Level.Debug, LogLevel.Debug)]
    [DataRow(Level.Info, LogLevel.Information)]
    [DataRow(Level.Warning, LogLevel.Warning)]
    [DataRow(Level.Error, LogLevel.Error)]
    [DataRow(Level.Fatal, LogLevel.Critical)]
    public void ToLogLevel_MapsFaultLevel(Level level, LogLevel expected)
    {
        Assert.AreEqual(expected, MessagingEndpoints.ToLogLevel(level));
    }

    // With a real server the messaging port is still added (the guard must not disable the normal path).
    [TestMethod]
    public void MapMessaging_AddsMessagingPort()
    {
        var app = WebApplication.CreateBuilder().Build();

        app.MapMessaging(_ => { });

        CollectionAssert.Contains(app.Urls.ToList(), "http://0.0.0.0:8081");
    }

    // Build-time OpenAPI generation (GetDocument) and TestServer run the app without server addresses:
    // MapMessaging must not throw there (app.Urls would).
    [TestMethod]
    public void MapMessaging_WithoutServerAddresses_DoesNotThrow()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddSingleton<IServer, ServerWithoutAddresses>();
        var app = builder.Build();

        app.MapMessaging(_ => { });
    }

    private sealed class ServerWithoutAddresses : IServer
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
