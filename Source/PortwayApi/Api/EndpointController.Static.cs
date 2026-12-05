using Microsoft.AspNetCore.Mvc;
using PortwayApi.Classes;
using PortwayApi.Helpers;
using PortwayApi.Services;

namespace PortwayApi.Api;

public sealed partial class EndpointController
{
    /// <summary>
    /// Handles Static GET requests
    /// </summary>
    private async Task<IActionResult> HandleStaticGetRequest(
        string env,
        string endpointName,
        ODataReadOptions options,
        IReadOnlyList<string> optionNames)
    {
        try
        {
            if (!TryResolveEndpoint(EndpointType.Static, endpointName, null, out var endpoint, out var resolveError))
            {
                return resolveError;
            }

            if (options.Refusal(optionNames, StaticRequestHandler.SupportedOptions(endpoint)) is { } refusedOption)
                return PortwayResults.BadRequest(refusedOption);

            return await _staticRequestHandler.HandleAsync(HttpContext, endpoint, env, endpointName, options, optionNames.Count > 0);
        }
        catch (Exception ex)
        {
            return HandleUnexpectedError(ex, "static content", endpointName, "Error serving static content");
        }
    }
}
