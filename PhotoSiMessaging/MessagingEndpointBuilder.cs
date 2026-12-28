using System.Reflection;
using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace PhotoSiMessaging;

// What AddRpc/AddPubSub return: the endpoint just added, to configure it. As with MapPost (and MapHub, MapGrpcService),
// the next endpoint is not chained here but added on the MessagingRouteBuilder. ASP.NET's extensions on
// IEndpointConventionBuilder (AddEndpointFilter, WithMetadata) apply to this endpoint only; its filters run inside
// those of the MapMessaging group, so what they throw gets the same 550/500 fault mapping as the handler.
public sealed class MessagingEndpointBuilder : IEndpointConventionBuilder
{
    private readonly RouteHandlerBuilder _route;
    private readonly RouteServices _services;

    internal MessagingEndpointBuilder(RouteHandlerBuilder route, RouteServices services)
    {
        _route = route;
        _services = services;
    }

    // Runs a FluentValidation validator (resolved from DI) on the inbound message BEFORE the handler. On failure it
    // throws ValidationException (INVALID_MESSAGE): the MapMessaging filter turns it into a 550 fault, rpc and pubSub
    // alike. The service registers TValidator. A validator of a message the handler does not take stops the startup: it
    // would never run, and every message would go through unvalidated.
    public MessagingEndpointBuilder AddValidator<TValidator>()
        where TValidator : class, IValidator
    {
        var messageTypes = ValidatedTypes(typeof(TValidator));
        if (messageTypes.Count > 0 && !TakesAny(_services.Handler, messageTypes))
        {
            throw new InvalidOperationException(
                $"{_services.Url}: AddValidator<{MessagingRouteBuilder.TypeName(typeof(TValidator))}> validates {string.Join(", ", messageTypes.Select(MessagingRouteBuilder.TypeName))}, but the handler has no parameter of that type: no message would be validated.");
        }

        _services.Validators.Add(typeof(TValidator));
        _route.AddEndpointFilter(async (context, next) =>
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

    // The T of each IValidator<T>. Empty for a validator that is only an IValidator: it doesn't say what it validates.
    private static List<Type> ValidatedTypes(Type validator) =>
        validator.GetInterfaces().Append(validator)
            .Where(type => type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IValidator<>))
            .Select(type => type.GetGenericArguments()[0])
            .ToList();

    // The filter's match (CanValidateInstancesOfType) on the declared types. Both ways: a parameter declared as a base
    // type may receive the validated one (polymorphic JSON).
    private static bool TakesAny(MethodInfo handler, List<Type> messageTypes) =>
        handler.GetParameters()
            .Select(parameter => Nullable.GetUnderlyingType(parameter.ParameterType) ?? parameter.ParameterType)
            .Any(type => messageTypes.Any(message => message.IsAssignableFrom(type) || type.IsAssignableFrom(message)));

    public void Add(Action<EndpointBuilder> convention) => _route.Add(convention);

    public void Finally(Action<EndpointBuilder> finallyConvention) => _route.Finally(finallyConvention);
}
