using System.Drawing;
using System.Globalization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>Optional operator endpoint for image generation.</summary>
/// <remarks>
/// This endpoint is outside an agent run. It returns the observed usage to the
/// caller but never writes a <c>tool_invocations</c> row, because that table has
/// a required run id. Use <c>generate_image</c> when durable run metering is needed.
/// </remarks>
#pragma warning disable MEAI001
internal static class ImageEndpoints
{
    /// <summary>Maps the enabled image-generation endpoint.</summary>
    public static void Map(IEndpointRouteBuilder builder, TraconRolePolicies roles)
    {
        builder.MapPost("/api/images/generate", GenerateAsync)
            .RequireRole(roles.Operator)
            .RequireApiKeyScope(ApiKeyScope.RunsWrite)
            .WithName("TraconGenerateImage")
            .WithTags("Tracon", "Images")
            .WithSummary("Generates images and saves them as attachments.")
            .Accepts<ImageGenerationOperatorRequest>("application/json")
            .Produces<ImageGenerationOperatorResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .WithDescription(
                "This is an operator action outside a run. Generated images are saved as attachments and " +
                "the response returns their descriptors and configured cost. 'provider' and 'model' choose what draws; " +
                "without them the configured default draws. An unregistered provider, or one with no model, returns 400. " +
                "To record usage in tool_invocations, use the agent's generate_image tool instead. A tenant with its own binding for " +
                "openai, azure-openai or google draws on its own credential. Returns 403 when the tenant's egress policy " +
                "does not allow the image provider, when its binding's key has no value, or when it has its own credential and the " +
                "generator cannot use it (a generator of the host's own): the image is not generated on the setup credential.");
    }

    private static async Task<Results<Ok<ImageGenerationOperatorResponse>, ProblemHttpResult>> GenerateAsync(
        HttpContext httpContext,
        ImageGeneratorResolver imageGeneratorResolver,
        ImageProviderSelection imageSelection,
        ImagePricing pricing,
        ImageAttachmentWriter attachmentWriter,
        ITenantContext tenantContext,
        IAuditActorResolver actorResolver,
        CancellationToken cancellationToken)
    {
        var (bound, bindError) = await RequestBodyBinding
            .ReadAsync<ImageGenerationOperatorRequest>(httpContext, cancellationToken)
            .ConfigureAwait(false);

        if (bindError is not null)
        {
            return bindError;
        }

        var request = bound!;

        // The id only labels the attachments, but it goes into the same 200-character column as a session's own.
        if (SessionIdLimits.Check(request.SessionId, "sessionId") is { } sessionIdProblem)
        {
            return sessionIdProblem;
        }

        if (string.IsNullOrWhiteSpace(request.Prompt))
        {
            return TypedResults.Problem(
                title: "Prompt empty",
                detail: "'prompt' is required.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        var options = imageSelection.Options;
        var count = request.Count ?? 1;

        if (count < 1)
        {
            return TypedResults.Problem(
                title: "Image count invalid",
                detail: "'count' must be a positive integer.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        if (count > options.MaxImagesPerRequest)
        {
            return TypedResults.Problem(
                title: "Image count too high",
                detail: $"The image count is {count}; the limit is {options.MaxImagesPerRequest}.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        if (!TryParseSize(request.Size, out var size, out var sizeKey))
        {
            return TypedResults.Problem(
                title: "Image size invalid",
                detail: "'size' must use the WIDTHxHEIGHT form, for example '1024x1024'.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        ImageSelection chosen;

        try
        {
            // One read: the provider, its model and its settings belong together.
            chosen = imageSelection.Select(request.Provider, request.Model);
        }
        catch (TraconException exception)
        {
            // Nothing was sent: the request names a provider that is not registered, or one with no model. The message names
            // the provider and the setting only.
            return TypedResults.Problem(
                title: "Image provider or model not available",
                detail: exception.Message,
                statusCode: StatusCodes.Status400BadRequest);
        }

        try
        {
            // The tenant's egress policy and its own credential are
            // checked before the prompt leaves the process.
            var generator = await imageGeneratorResolver
                .ResolveForTenantAsync(tenantContext.TenantId, chosen.Provider, cancellationToken)
                .ConfigureAwait(false);

            var generated = await generator
                .GenerateAsync(new ImageGenerationRequest(request.Prompt), chosen.ToOptions(count, size), cancellationToken)
                .ConfigureAwait(false);

            if (generated.Contents.Count == 0)
            {
                throw new TraconException("The image provider returned no image content.");
            }

            var usage = pricing.Measure(
                chosen.Provider,
                chosen.Model,
                sizeKey,
                generated.Contents.Count,
                generated.Usage?.OutputTokenCount);

            var attachments = await attachmentWriter
                .WriteAsync(
                    generated.Contents,
                    tenantContext.TenantId,
                    request.SessionId,
                    runId: null,
                    createdBy: actorResolver.Resolve(),
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            return TypedResults.Ok(new ImageGenerationOperatorResponse
            {
                Attachments = attachments,
                Usage = new ToolCallUsage
                {
                    Unit = usage.Unit,
                    Quantity = usage.Quantity,
                    Cost = usage.Cost,
                    Currency = usage.Currency,
                    Provider = chosen.Provider,
                    Model = chosen.Model,
                },
            });
        }
        catch (TraconTenantProviderRefusedException exception)
        {
            // The tenant's own rule, not a provider failure: 403, as for live
            // voice. The message names the tenant and the provider only.
            return TypedResults.Problem(
                title: "Image provider not available for this tenant",
                detail: exception.Message,
                statusCode: StatusCodes.Status403Forbidden);
        }
        catch (TraconException exception)
        {
            return TypedResults.Problem(
                title: "Image could not be generated",
                detail: exception.Message,
                statusCode: StatusCodes.Status502BadGateway);
        }
        catch (HttpRequestException)
        {
            return TypedResults.Problem(
                title: "Image could not be generated",
                detail: "The image provider or generated-image address could not be reached.",
                statusCode: StatusCodes.Status502BadGateway);
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, cancellationToken))
        {
            // Provider SDKs do not share one exception base type. OpenAI, Azure,
            // and Google can all report an expected provider rejection with a
            // different concrete exception. Letting one escape would turn a
            // provider failure into an unhandled 500 instead of the documented
            // operator-facing 502.
            var correlationId = SafeErrorText.NewCorrelationId();

            httpContext.RequestServices.GetRequiredService<ILoggerFactory>()
                .CreateLogger("Tracon.ImageEndpoints")
                .LogError(exception, "Image generation failed. (ref: {CorrelationId})", correlationId);

            return TypedResults.Problem(
                title: "Image could not be generated",
                detail: SafeErrorText.ForPersistence(exception, correlationId),
                statusCode: StatusCodes.Status502BadGateway);
        }
    }

    private static bool TryParseSize(string? value, out Size? size, out string? key)
    {
        size = null;
        key = null;

        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        var separator = value.IndexOf('x', StringComparison.OrdinalIgnoreCase);

        if (separator < 1 || separator == value.Length - 1 ||
            !int.TryParse(value[..separator], NumberStyles.Integer, CultureInfo.InvariantCulture, out var width) ||
            !int.TryParse(value[(separator + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var height) ||
            width < 1 || height < 1)
        {
            return false;
        }

        size = new Size(width, height);
        key = $"{width}x{height}";
        return true;
    }
}
#pragma warning restore MEAI001
