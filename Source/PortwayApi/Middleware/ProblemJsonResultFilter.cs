using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using PortwayApi.Helpers;

namespace PortwayApi.Middleware;

/// <summary>
/// Writes every controller error record as application/problem+json
/// </summary>
public sealed class ProblemJsonResultFilter : IAlwaysRunResultFilter
{
    public void OnResultExecuting(ResultExecutingContext context)
    {
        if (context.Result is ObjectResult { Value: IErrorResponse error } result)
        {
            var status = result.StatusCode ?? StatusCodes.Status500InternalServerError;
            result.Value = ProblemJson.Body(error, status);
            result.StatusCode = status;
            result.ContentTypes.Clear();
            result.ContentTypes.Add(ProblemJson.MediaType);
        }
    }

    public void OnResultExecuted(ResultExecutedContext context)
    {
    }
}
