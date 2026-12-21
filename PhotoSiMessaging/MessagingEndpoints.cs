using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Hosting.Server;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PhotoSiMessaging.Exceptions;

namespace PhotoSiMessaging;

// Broker surface consumed by sidecarmq (photosi-it/sidecarmq). What to consume is in deployment.yml (topics, queues,
// prefetch, DMQ), which the sidecar reads as messaging.yaml: it delivers each message by POSTing to the endpoint's url,
// derived from the name, and reads GET /_init once at startup, to check that the app exposes the endpoints of its group.

// An AddRpc/AddPubSub declaration. Type: "rpc" / "pubsub", as in deployment.yml.
internal sealed record EndpointRegistration(string Name, string Type, string Url);

// CONTRACT with sidecarmq, GET /_init: the names of the endpoints the app serves, grouped by type, each list sorted.
// The shape of codeEndpoints in messaging.yaml, so the sidecar compares like with like. Names only: the sidecar derives
// the url from the name, topics and queues are in messaging.yaml. No jobs: the app does not serve them. No groups
// either: the app does not know them, so the sidecar picks from messaging.yaml the endpoints of its group and checks
// that each one is in the list of its type. Both lists are always there, empty when the service has no endpoint of
// that type (an rpc-only or a pubSub-only service); whether that is right is up to messaging.yaml. The JSON names are
// fixed here, whatever JSON options the service sets. The sidecar ignores the keys it does not know: a key added later
// does not break the sidecars already running.
internal sealed record InitResponse(
    [property: JsonPropertyName("rpc")] IReadOnlyList<string> Rpc,
    [property: JsonPropertyName("pubsub")] IReadOnlyList<string> PubSub)
{
    internal static InitResponse From(IReadOnlyList<EndpointRegistration> endpoints) =>
        new(Names(endpoints, "rpc"), Names(endpoints, "pubsub"));

    private static List<string> Names(IEnumerable<EndpointRegistration> endpoints, string type) =>
        endpoints.Where(endpoint => endpoint.Type == type)
            .Select(endpoint => endpoint.Name)
            .Order(StringComparer.Ordinal)
            .ToList();
}

// Endpoint metadata of a job's route: how `--run-job` (MessagingJobRunner) finds the job's endpoint and builds its
// in-memory request (url, messaging port).
internal sealed record JobEndpointMetadata(string Name, string Url, int Port);

// An AddJob declaration: the job's name under `jobs` in deployment.yml and its handler. A route only in a
// --run-job process (MessagingRouteBuilder.MapJobRoutes).
internal sealed record JobRegistration(string Name, Delegate Handler);

// What a route takes from DI, checked against the container by MapMessaging (FindUnregisteredServices).
internal sealed record RouteServices(string Url, MethodInfo Handler, List<Type> Validators);

public class MessagingRouteBuilder
{
    private readonly RouteGroupBuilder _group;
    private readonly int _port;
    private readonly List<EndpointRegistration> _endpoints = [];
    private readonly List<RouteServices> _routes = [];
    private readonly List<JobRegistration> _jobRegistrations = [];
    private RouteHandlerBuilder? _lastRoute;

    // the names of deployment.yml, kebab-case as the RFC wants them (lowercase letters, digits and '-', starting with
    // a letter): rpc and pubSub endpoints (`rpc.endpoints`, `pubsub.endpoints`, the route's last segment) and jobs
    // (`jobs.<name>`, so `--run-job <name>` and the CronJobs)
    private static readonly Regex Name = new(@"^[a-z][a-z0-9-]*\z", RegexOptions.CultureInvariant);

    internal MessagingRouteBuilder(RouteGroupBuilder group, int port = MessagingEndpoints.DefaultPort)
    {
        _group = group;
        _port = port;
    }

    internal IReadOnlyList<EndpointRegistration> Endpoints => _endpoints;

    internal IReadOnlyList<JobRegistration> JobRegistrations => _jobRegistrations;

    // Rpc: the name under `rpc.endpoints` of a group in deployment.yml, on POST /rpc/<name>. The topics
    // (`subscription`, `external-subscription`) and the queue are in the file. The HTTP response body is the RPC reply.
    public MessagingRouteBuilder AddRpc(string name, Delegate handler)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (!Name.IsMatch(name))
        {
            throw new ArgumentException($"AddRpc \"{name}\": an rpc name is lowercase letters, digits and '-', starting with a letter, as under `rpc.endpoints` in deployment.yml.", nameof(name));
        }

        return Add(nameof(AddRpc), "rpc", name, handler);
    }

    // Subscriber: the name under `pubsub.endpoints` of a group in deployment.yml, on POST /pubsub/<name>. One queue with
    // all the topics of its `subscriptions`; prefetch, dmq and the rest are in the file too. The sidecar passes the
    // topic a message came from in the X-Photosi-Topic header.
    public MessagingRouteBuilder AddPubSub(string name, Delegate handler)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (!Name.IsMatch(name))
        {
            throw new ArgumentException($"AddPubSub \"{name}\": a pubSub name is lowercase letters, digits and '-', starting with a letter, as under `pubsub.endpoints` in deployment.yml.", nameof(name));
        }

        return Add(nameof(AddPubSub), "pubsub", name, handler);
    }

    // Scheduled job: the schedule lives in deployment.yml under `jobs.<name>`, one k8s CronJob per
    // schedule, and each CronJob runs `--run-job <name>` in a pod of its own (MessagingJobRunner.RunMessagingAsync).
    // The service never exposes the job: no route on the messaging port, no /_init entry. Its route exists only in a
    // --run-job process, where no server listens, on /_job/<name>: never /pubsub/<name>, so the same handler can also
    // be a pubSub subscriber with the same name (the job started by a message). No payload: a handler parameter
    // bound from the body fails the run.
    public MessagingRouteBuilder AddJob(string name, Delegate handler)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(handler);
        if (!Name.IsMatch(name))
        {
            throw new ArgumentException($"AddJob \"{name}\": a job name is lowercase letters, digits and '-', starting with a letter, as under `jobs` in deployment.yml.", nameof(name));
        }

        if (_jobRegistrations.Any(job => job.Name == name))
        {
            throw new ArgumentException($"AddJob \"{name}\": the job is already registered.", nameof(name));
        }

        _jobRegistrations.Add(new JobRegistration(name, handler));
        // its DI services are checked at startup in the service too: the CronJob's pod builds the same container
        _routes.Add(new RouteServices(JobUrl(name), handler.Method, []));
        // nothing to chain AddValidator to: a job has no message
        _lastRoute = null;
        return this;
    }

    // --run-job only (MapMessaging): the AddJob handlers become routes of the messaging group, with its filters (the
    // 550/500 fault mapping), and the runner finds them through their metadata.
    internal void MapJobRoutes()
    {
        foreach (var job in _jobRegistrations)
        {
            var url = JobUrl(job.Name);
            _group.MapPost(url, job.Handler)
                .WithMetadata(new JobEndpointMetadata(job.Name, url, _port));
        }
    }

    internal static string JobUrl(string name) => $"/_job/{name}";

    // Runs a FluentValidation validator (resolved from DI) on the inbound message BEFORE the handler.
    // Chain it right after AddPubSub/AddRpc — it applies to that last-mapped route. On failure it
    // throws ValidationException (INVALID_MESSAGE): the MapMessaging filter turns it into a 550 fault,
    // rpc and pubSub alike. The service registers TValidator.
    public MessagingRouteBuilder AddValidator<TValidator>()
        where TValidator : class, IValidator
    {
        if (_lastRoute is null)
        {
            throw new InvalidOperationException("AddValidator must be chained after AddPubSub/AddRpc (an AddJob job has no message to validate).");
        }

        _routes[^1].Validators.Add(typeof(TValidator));
        _lastRoute.AddEndpointFilter(async (context, next) =>
        {
            var validator = context.HttpContext.RequestServices.GetRequiredService<TValidator>();
            // the message type is inferred from the validator: pick the handler argument it can validate
            var message = context.Arguments.FirstOrDefault(argument => argument is not null && validator.CanValidateInstancesOfType(argument.GetType()));
            if (message is not null)
            {
                await MessagingEndpoints.ValidateOrThrowAsync(validator, message);
            }

            return await next(context);
        });

        return this;
    }

    private MessagingRouteBuilder Add(string method, string type, string name, Delegate handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        // route and /_init entry come from the same call: they cannot diverge
        var endpoint = new EndpointRegistration(name, type, MessagingEndpoints.EndpointUrl(type, name));
        // same url = same name; an rpc and a pubSub may share a name
        if (_endpoints.Find(other => other.Url == endpoint.Url) is { } existing)
        {
            throw new ArgumentException($"{method} \"{name}\": \"{existing.Name}\" is already registered on {existing.Url}.", nameof(name));
        }

        _lastRoute = _group.MapPost(endpoint.Url, handler);
        _endpoints.Add(endpoint);
        _routes.Add(new RouteServices(endpoint.Url, handler.Method, []));
        return this;
    }

    // The services the routes take from DI are resolved only when a message arrives (GetRequiredService), so a
    // missing registration fails every message of that route (500) or a --run-job (exit 1), long after the deploy.
    // Checked against the built container, resolving nothing (no DbContext created, no connection opened): only
    // whether each type is registered. Its own dependencies are ValidateOnBuild's job (see the README).
    internal List<string> FindUnregisteredServices(IServiceProvider services)
    {
        // a third-party container may not answer the question: nothing to check against
        if (services.GetService<IServiceProviderIsService>() is not { } isService)
        {
            return [];
        }

        var isKeyedService = isService as IServiceProviderIsKeyedService;
        var nullability = new NullabilityInfoContext();
        var unregistered = new List<string>();
        foreach (var route in _routes)
        {
            foreach (var parameter in route.Handler.GetParameters())
            {
                var attributes = parameter.GetCustomAttributes(inherit: true);
                var keyed = attributes.OfType<FromKeyedServicesAttribute>().FirstOrDefault();
                // only the explicit ones: an unattributed parameter is a service only if Minimal API finds it
                // registered, and is bound from the body otherwise
                if (keyed is null && !attributes.OfType<IFromServiceMetadata>().Any())
                {
                    continue;
                }

                // optional as Minimal API reads it: a default value or a nullable type -> GetService, null if missing
                if (parameter.HasDefaultValue || nullability.Create(parameter).ReadState == NullabilityState.Nullable)
                {
                    continue;
                }

                var registered = keyed?.Key is { } key
                    ? isKeyedService?.IsKeyedService(parameter.ParameterType, key) ?? true
                    : isService.IsService(parameter.ParameterType);
                if (!registered)
                {
                    var keyText = keyed?.Key is { } k ? $" with key \"{k}\"" : "";
                    unregistered.Add($"{route.Url}: parameter {parameter.Name} needs {TypeName(parameter.ParameterType)}{keyText}");
                }
            }

            unregistered.AddRange(route.Validators
                .Where(validator => !isService.IsService(validator))
                .Select(validator => $"{route.Url}: AddValidator needs {TypeName(validator)}"));
        }

        return unregistered;
    }

    // "System.Collections.Generic.IEnumerable<Foo.Bar>", not the reflection "IEnumerable`1[[...]]"
    private static string TypeName(Type type)
    {
        if (!type.IsGenericType)
        {
            return (type.FullName ?? type.Name).Replace('+', '.');
        }

        var name = type.GetGenericTypeDefinition().FullName ?? type.Name;
        return $"{name[..name.IndexOf('`')].Replace('+', '.')}<{string.Join(", ", type.GetGenericArguments().Select(TypeName))}>";
    }
}

public static class MessagingEndpoints
{
    internal const int DefaultPort = 8081;

    // CONTRACT with sidecarmq and the deployment generator: an endpoint of deployment.yml is served on
    // POST /<rpc|pubsub>/<name>, the name as it is (lowercase, by the naming rule). The sidecar derives the url from the
    // name in messaging.yaml, it doesn't read it from here: changing the rule breaks every service.
    internal const string RpcRoute = "/rpc";
    internal const string PubSubRoute = "/pubsub";

    // type: "rpc" / "pubsub", as in deployment.yml
    internal static string EndpointUrl(string type, string name) =>
        $"{(type == "rpc" ? RpcRoute : PubSubRoute)}/{name}";

    // Maps the subscribers + GET /_init and registers the dedicated listener.
    // Everything is excluded from OpenAPI and answers only on the messaging port: expose only
    // the public port on the k8s Service and these routes stay reachable solely by the sidecar
    // over localhost.
    public static void MapMessaging(this WebApplication app, Action<MessagingRouteBuilder> subscribers, int port = DefaultPort)
    {
        MapMessaging(app, subscribers, port, Environment.GetCommandLineArgs());
    }

    // args: the process's command line (--run-job), a parameter for the tests
    internal static void MapMessaging(WebApplication app, Action<MessagingRouteBuilder> subscribers, int port, IReadOnlyList<string> args)
    {
        // app.Urls needs a real server: build-time OpenAPI generation (GetDocument) and TestServer have none, and
        // app.Urls throws there. No server addresses = nothing to listen on, so the port is simply not added.
        app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses.Add($"http://0.0.0.0:{port}");

        // A malformed body fails [FromBody] binding BEFORE the endpoint filters run, so the BaseException filter
        // below can't catch it. With ThrowOnBadRequest=true (set in AddMessagingClient) it surfaces here as a
        // BadHttpRequestException; turn it into an INVALID_MESSAGE ValidationException carrying the deserializer's
        // message (the FaaS main-runtime behaviour) — logged clearly for EVERY messaging endpoint, rpc and pubSub,
        // instead of Minimal API's opaque 400 that tells the caller nothing.
        app.Use(async (HttpContext context, RequestDelegate next) =>
        {
            try
            {
                await next(context);
            }
            catch (BadHttpRequestException ex) when (
                context.Request.Path.StartsWithSegments(RpcRoute) ||
                context.Request.Path.StartsWithSegments(PubSubRoute))
            {
                var fault = new Exceptions.ValidationException(ex.InnerException?.Message ?? ex.Message, ex);
                context.RequestServices.GetRequiredService<ILoggerFactory>()
                    .CreateLogger(typeof(MessagingEndpoints).FullName!)
                    .Log(ToLogLevel(fault.Level), fault, "Messaging {Path} rejected: malformed request body", context.Request.Path.Value);

                context.Response.Clear();
                // 550 INVALID_MESSAGE for EVERY messaging endpoint (rpc + pubSub), matching the legacy
                // PhotosiMessageClient middleware (which converted any 400 -> 550 transversally). Safe for pubSub:
                // sidecarmq's DEFAULT_RETRY_STRATEGY redelivers ONLY 502-504, so a 550 is not looped — it goes to
                // the BadPubSubMessage (dead-letter) queue and is acked, like the FaaS bad-message queue.
                context.Response.StatusCode = 550;
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync(SerializeFault(fault));
            }
        });

        var group = app.MapGroup("").ExcludeFromDescription();

        group.AddEndpointFilter(async (context, next) =>
        {
            if (context.HttpContext.Connection.LocalPort != port)
            {
                return Results.NotFound();
            }

            return await next(context);
        });

        // Server half of the typed round-trip: a handler that throws a BaseException answers
        // 550 + {ExceptionCode,...} (the contract read by MessagingClient.FromFault and by
        // sls-messaging), not degrade into a 500 -> SOMETHING_WENT_WRONG. Rpc AND pubSub alike,
        // mirroring the FaaS main-runtime (ServerLifecycle: any exception carrying a PmsResponse
        // -> 550, whatever the trigger). On pubSub the sidecar reads the 550 as a business
        // outcome: bad-messaged + acked, excluded from function_failures_total and never parked
        // in the DMQ.
        group.AddEndpointFilter(async (context, next) =>
        {
            try
            {
                return await next(context);
            }
            catch (BaseException ex)
            {
                // catching it here means ASP.NET no longer logs it as unhandled: without this
                // log the fault would reach the caller but the server would lose every trace of it
                context.HttpContext.RequestServices
                    .GetRequiredService<ILoggerFactory>()
                    .CreateLogger(typeof(MessagingEndpoints).FullName!)
                    .Log(ToLogLevel(ex.Level), ex, "Messaging handler {Path} faulted with {Code}", context.HttpContext.Request.Path.Value, ex.Code);

                return Results.Text(SerializeFault(ex), "application/json", statusCode: 550);
            }
            catch (Exception ex) when (!context.HttpContext.RequestAborted.IsCancellationRequested)
            {
                // Unhandled (non-PMS) exception: mirror the FaaS main-runtime, which answered
                // 500 + the exception message as the body. In production a bare ASP.NET 500 has an
                // EMPTY body, and the sidecar copies the wire into the bad-message/DMQ envelope's
                // errorDescription — without this, parked messages read "HTTP 500: " and are
                // undiagnosable. Logged at Error, so Sentry still gets the full exception; these
                // endpoints answer only the sidecar on localhost, no detail leaks outside the pod.
                context.HttpContext.RequestServices
                    .GetRequiredService<ILoggerFactory>()
                    .CreateLogger(typeof(MessagingEndpoints).FullName!)
                    .LogError(ex, "Messaging handler {Path} crashed with {ExceptionType}", context.HttpContext.Request.Path.Value, ex.GetType().Name);

                return Results.Text($"{ex.GetType().Name}: {ex.Message}", "text/plain", statusCode: 500);
            }
        });

        var builder = new MessagingRouteBuilder(group, port);
        subscribers(builder);

        // `--run-job <Name>`: this process runs one job and never serves (RunMessagingAsync). Only here the AddJob
        // jobs get their routes, which the service never exposes.
        var runJob = MessagingJobRunner.GetRunJobName(args) is not null;
        if (runJob)
        {
            builder.MapJobRoutes();
        }

        // Stops the pod at startup (a rollout that never goes ready) and a --run-job before the job runs. Not in the
        // pipeline's build-time OpenAPI generation (the openapi-document stage): it runs Program.cs without the pod's
        // env, so without the registrations depending on it (e.g. Redis only with REDIS_CONFIGURATION), and needs only
        // the routes.
        var unregistered = IsGeneratingOpenApiDocument() ? [] : builder.FindUnregisteredServices(app.Services);
        if (unregistered.Count > 0)
        {
            throw new InvalidOperationException(
                $"MapMessaging: {unregistered.Count} service(s) taken by the messaging handlers are not registered in DI, every message of those routes would fail:"
                + string.Concat(unregistered.Select(line => $"{Environment.NewLine}  - {line}")));
        }

        // `--run-job <Name>` runs in RunMessagingAsync and never starts the app: if it starts anyway, Program.cs
        // is still on app.Run() — stop instead of serving forever under a k8s Job.
        if (runJob)
        {
            MessagingJobRunner.StopOnStartup(app);
        }

        var init = InitResponse.From(builder.Endpoints);
        group.MapGet("/_init", () => Results.Ok(init));
    }

    // `dotnet build -p:OpenApiGenerateDocumentsOnBuild=true` runs Program.cs inside the GetDocument.Insider tool
    // (Microsoft.Extensions.ApiDescription.Server): the check ASP.NET's docs suggest for that run.
    private static bool IsGeneratingOpenApiDocument() =>
        Assembly.GetEntryAssembly()?.GetName().Name == "GetDocument.Insider";

    // Validate a message with its FluentValidation validator; on failure raise the INVALID_MESSAGE fault
    // with each error under Data + a JSON Detail ("{ErrorCode} on {PropertyName}": "{message}"), so the
    // caller receives a structured 550 (the same shape as the sls AbstractValidator extension).
    internal static async Task ValidateOrThrowAsync(IValidator validator, object message)
    {
        var result = await validator.ValidateAsync(new ValidationContext<object>(message));
        if (result.IsValid)
        {
            return;
        }

        // Exceptions.ValidationException (our 550 fault), NOT FluentValidation.ValidationException.
        var exception = new Exceptions.ValidationException($"Invalid {message.GetType().Name}");
        var detail = new JsonObject();
        foreach (var error in result.Errors)
        {
            var key = $"{error.ErrorCode} on {error.PropertyName}";
            exception.Data[key] = error.ErrorMessage;
            detail[key] = error.ErrorMessage; // indexer overwrites, so duplicate (code, property) pairs are safe
        }

        exception.Detail = detail.ToString();
        throw exception;
    }

    // 550 fault serialized in PascalCase (ExceptionCode/...) with System.Text.Json's DEFAULT
    // options, NOT ASP.NET's camelCase web defaults: sls-messaging (C#) and sls-messaging-python
    // deserialize the fault case-sensitively on PascalCase and otherwise break (the python
    // client's Rust core .unwrap()s -> panic). Our clients (PhotoSiMessaging, sls-messaging-rust)
    // are case-insensitive, so PascalCase works for everyone.
    internal static string SerializeFault(BaseException ex)
    {
        // complex Detail -> JSON, not ToString() (which would give only the type name)
        var detail = ex.Detail as string ?? (ex.Detail is null ? null : JsonSerializer.Serialize(ex.Detail));
        return JsonSerializer.Serialize(new ResponseException(ex.Code, ex.Message, detail));
    }

    internal static LogLevel ToLogLevel(Level level) => level switch
    {
        Level.Debug => LogLevel.Debug,
        Level.Info => LogLevel.Information,
        Level.Warning => LogLevel.Warning,
        Level.Fatal => LogLevel.Critical,
        _ => LogLevel.Error,
    };
}
