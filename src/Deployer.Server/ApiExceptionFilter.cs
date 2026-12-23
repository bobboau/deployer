using Deployer.Core;
using Deployer.Shared;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Deployer.Server;

/// <summary>Maps Core's exceptions to HTTP: validation failures to 400 with the error list, missing things to 404.</summary>
public sealed class ApiExceptionFilter : IExceptionFilter
{
    public void OnException(ExceptionContext context)
    {
        context.Result = context.Exception switch
        {
            ValidationFailedException invalid => new BadRequestObjectResult(new ErrorDto(invalid.Errors)),
            NotFoundException missing => new NotFoundObjectResult(new ErrorDto([missing.Message])),
            _ => null,
        };
        context.ExceptionHandled = context.Result is not null;
    }
}
