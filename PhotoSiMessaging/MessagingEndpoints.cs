using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Hosting.Server;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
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

// Broker surface consumed by sidecarmq (photosi-it/sidecarmq): at startup the sidecar calls
// GET /_init, provisions the Solace queues/subscriptions from that contract, and delivers
// messages by POSTing to the handler urls.

// PrefetchCount applies only to pubSub queues (the sidecar ignores it for rpc): null = omitted from the JSON.
// CreateDmq (pubSub only): true = the sidecar provisions a "<queueName>.DMQ" queue and points the
// subscription queue's deadMsgQueue at it; null (rpc, or pubSub without the flag) so existing /_init
// payloads stay byte-identical.
internal record InitMessage(string ConsumerIdentifier, string Directory, string Name, int? PrefetchCount, string Type, string Url, bool? CreateDmq = null);

internal record InitResponse(List<InitMessage> Messages);

// Maps 1:1 onto the k8s CronJob concurrencyPolicy.
public enum JobConcurrency
{
    Allow,
    Forbid,
    Replace,
}

// A MapJob declaration: exported by --dump-jobs, materialized as a k8s CronJob by the deploy pipeline.
internal sealed record JobDefinition(string Directory, string Name, string Cron, JobConcurrency Concurrency, string? Payload);

// Endpoint metadata of a job's route, MapJob or AddJob: how `--run-job` (MessagingJobRunner) finds the job's
// endpoint and builds the in-memory request the sidecar would have sent (url, body, messaging port).
// Directory: MapJob only. Body: the MapJob payload, "{}" without one; null for AddJob, whose jobs take no payload.
internal sealed record JobEndpointMetadata(string? Directory, string Name, string Url, int Port, string? Body)
{
    // name of the run's span and logs: "<Directory>/<Name>" for MapJob, the name alone for AddJob
    public string Resource => Directory is null ? Name : $"{Directory}/{Name}";
}

// An AddJob declaration: the job's name under `jobs` in deployment.yml and its handler. A route only in a
// --run-job process (MessagingRouteBuilder.MapJobRoutes).
internal sealed record JobRegistration(string Name, Delegate Handler);

// What a route takes from DI, checked against the container by MapMessaging (FindUnregisteredServices).
internal sealed record RouteServices(string Url, MethodInfo Handler, List<Type> Validators);

public class MessagingRouteBuilder
{
    private readonly RouteGroupBuilder _group;
    private readonly string _consumerTag;
    private readonly int _port;
    private readonly List<InitMessage> _messages = [];
    private readonly List<JobDefinition> _jobs = [];
    private readonly List<RouteServices> _routes = [];
    private readonly List<JobRegistration> _jobRegistrations = [];
    private RouteHandlerBuilder? _lastRoute;

    // the job names of deployment.yml (`jobs.<name>`), and so of `--run-job <name>` and of the CronJobs
    private static readonly Regex JobName = new(@"^[a-z][a-z0-9-]*\z", RegexOptions.CultureInvariant);

    internal MessagingRouteBuilder(RouteGroupBuilder group, string consumerTag, int port = MessagingEndpoints.DefaultPort)
    {
        _group = group;
        _consumerTag = consumerTag;
        _port = port;
    }

    internal IReadOnlyList<InitMessage> Messages => _messages;

    internal IReadOnlyList<JobDefinition> Jobs => _jobs;

    internal IReadOnlyList<JobRegistration> JobRegistrations => _jobRegistrations;

    // createDmq: the sidecar also provisions a dead-message queue named "<queueName>.DMQ" and configures
    // it as the subscription queue's deadMsgQueue on the broker (pubSub only: rpc is never dead-lettered).
    public MessagingRouteBuilder MapPubSub(string directory, string name, Delegate handler, int prefetchCount = 10, bool createDmq = false)
    {
        return Map("pubSub", directory, name, handler, prefetchCount, createDmq);
    }

    // the HTTP response body is the RPC reply
    public MessagingRouteBuilder MapRpc(string directory, string name, Delegate handler)
    {
        return Map("rpc", directory, name, handler, prefetchCount: null);
    }

    // Scheduled job. The handler is a plain pubSub subscriber — the broker queue guarantees the
    // tick runs on exactly ONE replica. The schedule itself lives in a k8s CronJob that publishes
    // the trigger message: the deploy pipeline materializes/reconciles it from `--dump-jobs`
    // (cron expression, concurrency policy and optional payload sent as the message body).
    // The same handler also runs from the command line, outside the broker: `--run-job <Name>`
    // (see MessagingJobRunner.RunMessagingAsync).
    public MessagingRouteBuilder MapJob(string directory, string name, string cron, Delegate handler,
        JobConcurrency concurrency = JobConcurrency.Forbid, object? payload = null)
    {
        // Il nome finisce nel CronJob k8s come "job-<kebab>", e k8s rifiuta i nomi CronJob oltre
        // i 52 caratteri (il controller appende ~11 char al Job generato). La pipeline NON lo
        // valida: il manifest invalido bloccherebbe in ArgoCD l'INTERA application del servizio,
        // a pipeline verde. Meglio non partire proprio, col nome esatto nel messaggio.
        var cronJobName = $"job-{MessagingEndpoints.ToKebabCase(name)}";
        if (cronJobName.Length > 52)
        {
            throw new ArgumentException($"MapJob {directory}/{name}: the k8s CronJob name \"{cronJobName}\" is {cronJobName.Length} characters, over the 52-character limit — shorten the job name.");
        }

        MapPubSub(directory, name, handler);
        var job = new JobDefinition(directory, name, cron, concurrency,
            payload is null ? null : JsonSerializer.Serialize(payload, JsonSerializerOptions.Web));
        _jobs.Add(job);
        _lastRoute!.WithMetadata(new JobEndpointMetadata(directory, name, _messages[^1].Url, _port, job.Payload ?? "{}"));
        return this;
    }

    // Job of the new flow (deployment.yml): the schedule lives in the file under `jobs.<name>`, one k8s CronJob per
    // schedule, and each CronJob runs `--run-job <name>` in a pod of its own (MessagingJobRunner.RunMessagingAsync).
    // The service never exposes the job: no route on the messaging port, no /_init entry. Its route exists only in a
    // --run-job process, where no server listens, on /_job/<name>: never /pubsub/<name>, so the same handler can also
    // be a pubSub subscriber with the same name (the job started by a message). No payload: a handler parameter
    // bound from the body fails the run.
    public MessagingRouteBuilder AddJob(string name, Delegate handler)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(handler);
        if (!JobName.IsMatch(name))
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
                .WithMetadata(new JobEndpointMetadata(Directory: null, Name: job.Name, Url: url, Port: _port, Body: null));
        }
    }

    internal static string JobUrl(string name) => $"/_job/{name}";

    // Runs a FluentValidation validator (resolved from DI) on the inbound message BEFORE the handler.
    // Chain it right after MapPubSub/MapRpc/MapJob — it applies to that last-mapped route. On failure it
    // throws ValidationException (INVALID_MESSAGE): the MapMessaging filter turns it into a 550 fault,
    // rpc and pubSub alike. The service registers TValidator.
    public MessagingRouteBuilder AddValidator<TValidator>()
        where TValidator : class, IValidator
    {
        if (_lastRoute is null)
        {
            throw new InvalidOperationException("AddValidator must be chained after MapPubSub/MapRpc/MapJob (an AddJob job has no message to validate).");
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

    private MessagingRouteBuilder Map(string type, string directory, string name, Delegate handler, int? prefetchCount, bool createDmq = false)
    {
        // route and /_init entry come from the same call: they cannot diverge
        var message = BuildInitMessage(_consumerTag, type, directory, name, prefetchCount, createDmq);
        _lastRoute = _group.MapPost(message.Url, handler);
        _messages.Add(message);
        _routes.Add(new RouteServices(message.Url, handler.Method, []));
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

    internal static InitMessage BuildInitMessage(string consumerTag, string type, string directory, string name, int? prefetchCount, bool createDmq = false)
    {
        return new InitMessage(
            ConsumerIdentifier: $"{consumerTag}/{directory}/{name}",
            Directory: directory,
            Name: name,
            PrefetchCount: prefetchCount,
            Type: type, // strings the sidecar switches on: "pubSub" / "rpc"
            Url: $"/api/{type}/{directory}/{name}",
            CreateDmq: createDmq ? true : null);
    }
}

public static class MessagingEndpoints
{
    internal const int DefaultPort = 8081;

    // Maps the subscribers + GET /_init and registers the dedicated listener.
    // Everything is excluded from OpenAPI and answers only on the messaging port: expose only
    // the public port on the k8s Service and these routes stay reachable solely by the sidecar
    // over localhost.
    //
    // consumerTag: default = SERVICE_NAME (env, present in every deployment) in CONSTANT_CASE,
    // e.g. "cart-service" -> "CART_SERVICE". It ends up in the Solace queue names: renaming it
    // means new queues, so pass it explicitly if SERVICE_NAME can change.
    public static void MapMessaging(this WebApplication app, Action<MessagingRouteBuilder> subscribers, string? consumerTag = null, int port = DefaultPort)
    {
        MapMessaging(app, subscribers, consumerTag, port, Environment.GetCommandLineArgs());
    }

    // args: the process's command line (--dump-jobs, --run-job), a parameter for the tests
    internal static void MapMessaging(WebApplication app, Action<MessagingRouteBuilder> subscribers, string? consumerTag, int port, IReadOnlyList<string> args)
    {
        consumerTag ??= ToConstantCase(Environment.GetEnvironmentVariable("SERVICE_NAME") ?? app.Environment.ApplicationName);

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
                context.Request.Path.StartsWithSegments("/api/rpc") ||
                context.Request.Path.StartsWithSegments("/api/pubSub"))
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
        // in the createDmq DMQ.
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

        var builder = new MessagingRouteBuilder(group, consumerTag, port);
        subscribers(builder);

        // CLI contract for the deploy pipeline: `dotnet <Service>.dll --dump-jobs` prints the
        // declared jobs as JSON and exits, so the pipeline can materialize/reconcile the k8s
        // CronJobs that publish each job's trigger message.
        if (args.Contains("--dump-jobs"))
        {
            Console.WriteLine(SerializeJobs(builder.Jobs));
            Environment.Exit(0);
        }

        // `--run-job <Name>`: this process runs one job and never serves (RunMessagingAsync). Only here the AddJob
        // jobs get their routes, which the service never exposes.
        var runJob = MessagingJobRunner.GetRunJobName(args) is not null;
        if (runJob)
        {
            builder.MapJobRoutes();
        }

        // Stops the pod at startup (a rollout that never goes ready) and a --run-job before the job runs. Not in the
        // pipeline's runs of Program.cs, without the pod's env and so without the registrations depending on it
        // (e.g. Redis only with REDIS_CONFIGURATION): --dump-jobs has exited above, and build-time OpenAPI
        // generation (the openapi-document stage) needs only the routes.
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

        var init = new InitResponse(builder.Messages.ToList());
        group.MapGet("/_init", () => Results.Ok(init));
    }

    // `dotnet build -p:OpenApiGenerateDocumentsOnBuild=true` runs Program.cs inside the GetDocument.Insider tool
    // (Microsoft.Extensions.ApiDescription.Server): the check ASP.NET's docs suggest for that run.
    private static bool IsGeneratingOpenApiDocument() =>
        Assembly.GetEntryAssembly()?.GetName().Name == "GetDocument.Insider";

    // Stable JSON contract consumed by the deploy pipeline (--dump-jobs). topic is the exact
    // Solace destination the CronJob curl publishes to.
    internal static string SerializeJobs(IReadOnlyList<JobDefinition> jobs)
    {
        return JsonSerializer.Serialize(new
        {
            jobs = jobs.Select(job => new
            {
                directory = job.Directory,
                name = job.Name,
                cron = job.Cron,
                concurrency = job.Concurrency.ToString(),
                topic = $"PhotosiMessage.{job.Directory}:Message.{job.Name}",
                payload = job.Payload is null ? (JsonElement?)null : JsonSerializer.Deserialize<JsonElement>(job.Payload),
            }),
        });
    }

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

    // Specchio ESATTO della kebab-izzazione della pipeline (`sed 's/\([A-Z]\)/-\1/g;s/^-//' | tr A-Z a-z`):
    // un trattino prima di OGNI maiuscola (consecutive comprese), poi tutto minuscolo.
    // "ProcessReadyToPickupOrders" -> "process-ready-to-pickup-orders"
    internal static string ToKebabCase(string source)
    {
        var result = new System.Text.StringBuilder(source.Length + source.Length / 2);
        foreach (var c in source)
        {
            if (char.IsUpper(c) && result.Length > 0)
            {
                result.Append('-');
            }

            result.Append(char.ToLowerInvariant(c));
        }

        return result.ToString();
    }

    // "cart-service" / "CartService" / "cart service" -> "CART_SERVICE"
    internal static string ToConstantCase(string source)
    {
        var result = new System.Text.StringBuilder(source.Length + source.Length / 2);

        for (var i = 0; i < source.Length; i++)
        {
            var c = source[i];

            if (c is '-' or ' ' or '_')
            {
                if (result.Length > 0 && result[^1] != '_')
                {
                    result.Append('_');
                }

                continue;
            }

            if (char.IsUpper(c) && i > 0 && (char.IsLower(source[i - 1]) || char.IsDigit(source[i - 1])) && result.Length > 0 && result[^1] != '_')
            {
                result.Append('_');
            }

            result.Append(char.ToUpperInvariant(c));
        }

        return result.ToString();
    }
}
