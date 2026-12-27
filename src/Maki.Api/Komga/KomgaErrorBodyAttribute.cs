using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.WebUtilities;

namespace Maki.Api.Komga;

/// <summary>
/// Gives an error status the body Komga gives it. Aidoku takes a server for Komga only when its 401
/// says <c>"error":"Unauthorized"</c>, which ASP.NET's problem details do not.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class KomgaErrorBodyAttribute : Attribute, IAlwaysRunResultFilter, IOrderedFilter
{
    /// <summary>Before the framework's own filter (-2000) turns the status into problem details.</summary>
    public int Order => -3000;

    public void OnResultExecuting(ResultExecutingContext context)
    {
        if (context.Result is not IClientErrorActionResult { StatusCode: >= 400 and var status })
        {
            return;
        }

        var reason = ReasonPhrases.GetReasonPhrase(status);
        context.Result = new ObjectResult(new KomgaError(
            DateTime.UtcNow, status, reason, reason, context.HttpContext.Request.Path)) { StatusCode = status };
    }

    public void OnResultExecuted(ResultExecutedContext context)
    {
    }
}
