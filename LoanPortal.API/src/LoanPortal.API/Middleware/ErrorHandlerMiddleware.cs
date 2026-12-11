using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Text.Json;
using LoanPortal.Core.Exceptions;
using Microsoft.Extensions.Logging;

namespace LoanPortal.API.Middleware;
public class ErrorHandlerMiddleware
{
  private readonly RequestDelegate _next;
  private readonly ILogger<ErrorHandlerMiddleware> _ilogger;

  public ErrorHandlerMiddleware(RequestDelegate next, ILogger<ErrorHandlerMiddleware> ilogger)
  {
    _next = next;
    _ilogger = ilogger;
  }

  public async Task Invoke(HttpContext context)
  {
    try
    {
      await _next(context);
    }
    catch (Exception error)
    {
      var (statusCode, message) = error switch
      {
        ImportValidationException => ((int)HttpStatusCode.BadRequest, error.Message),
        // ValidationException => ((int)HttpStatusCode.BadRequest, error.Message),
        XmlParseException => ((int)HttpStatusCode.BadRequest, error.Message),
        TemporaryPasswordExpiredException => ((int)HttpStatusCode.Forbidden, error.Message),
        ForbiddenException => ((int)HttpStatusCode.Forbidden, error.Message),
        NotFoundException => ((int)HttpStatusCode.NotFound, error.Message),
        KeyNotFoundException => ((int)HttpStatusCode.NotFound, error.Message),
        _ => ((int)HttpStatusCode.InternalServerError,
              "An unexpected error occurred. Please contact support with the correlation id shown below.")
      };

      // One event, with the exception object so the stack trace and inner
      // exceptions are preserved and searchable.
      // _logger.LogError(error,
      //   "Unhandled exception for {RequestMethod} {RequestPath} (CorrelationId: {CorrelationId})",
      //   context.Request.Method,
      //   context.Request.Path,
      //   context.TraceIdentifier);

      if (context.Response.HasStarted)
        return;

      var response = context.Response;
      response.ContentType = "application/json";
      int errorCode;
      switch (error)
      {
        case ImportValidationException:
          response.StatusCode = (int)HttpStatusCode.BadRequest;
          errorCode = (int)HttpStatusCode.BadRequest;
          break;
        case KeyNotFoundException e:
          response.StatusCode = (int)HttpStatusCode.NotFound;
          errorCode = (int)HttpStatusCode.NotFound;
          break;
        //case ValidationException ve:
        //  response.StatusCode = (int)HttpStatusCode.ba;
        //  errorCode = (int)HttpStatusCode.NotFound;
        //  break;
        default:
          response.StatusCode = (int)HttpStatusCode.InternalServerError;
          errorCode = (int)HttpStatusCode.InternalServerError;
          break;
      }

      _ilogger.LogError(error?.Message);
      _ilogger.LogError(error?.StackTrace);
      var result = JsonSerializer.Serialize(new
      {
        message = error.Message, //"Internal Server Error",
        errorCode,
      });

      await response.WriteAsync(result);
    }
  }
}
