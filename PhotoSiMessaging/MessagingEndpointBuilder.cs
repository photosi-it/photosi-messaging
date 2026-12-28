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
    // alike. The service registers TValidator.
    public MessagingEndpointBuilder AddValidator<TValidator>()
        where TValidator : class, IValidator
    {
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

    public void Add(Action<EndpointBuilder> convention) => _route.Add(convention);

    public void Finally(Action<EndpointBuilder> finallyConvention) => _route.Finally(finallyConvention);
}
