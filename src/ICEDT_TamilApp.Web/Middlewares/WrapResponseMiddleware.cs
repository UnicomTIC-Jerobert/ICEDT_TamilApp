using System;
using System.IO;
using System.Net;
using System.Security.Authentication;
using System.Text.Json;
using System.Threading.Tasks;
using Amazon.S3;
using ICEDT_TamilApp.Application.Exceptions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using System.Collections.Generic;
using System.Linq;

namespace ICEDT_TamilApp.Web.Middlewares
{
    public class WrapResponseMiddleware
    {
        private readonly RequestDelegate _next;
        private readonly ILogger<WrapResponseMiddleware> _logger;

        public WrapResponseMiddleware(RequestDelegate next, ILogger<WrapResponseMiddleware> logger)
        {
            _next = next;
            _logger = logger;
        }

        public async Task InvokeAsync(HttpContext context)
        {
            // Only wrap /api requests; let Swagger, Razor Pages, static files, and root/bot probes pass through untouched
            if (!context.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase))
            {
                await _next(context);
                return;
            }

            // Skip wrapping for multipart/form-data requests (file uploads)
            if (context.Request.ContentType != null &&
                context.Request.ContentType.StartsWith("multipart/form-data", StringComparison.OrdinalIgnoreCase))
            {
                await _next(context);
                return;
            }

            var originalBodyStream = context.Response.Body;
            using var newBodyStream = new MemoryStream();
            context.Response.Body = newBodyStream;

            try
            {
                await _next(context);

                // Check for 404 Not Found from the pipeline and convert it to our custom exception
                if (context.Response.StatusCode == 404 && !context.Response.HasStarted)
                {
                    throw new NotFoundException("The requested endpoint was not found.");
                }

                // Restore the original body stream
                context.Response.Body = originalBodyStream;

                // Rewind the memory stream to the beginning to read its content
                newBodyStream.Seek(0, SeekOrigin.Begin);

                // --- FIX 2: Gracefully handle file types, non-JSON responses, and empty responses ---
                // If the response is a file, non-JSON (e.g. HTML/text), or empty (like 204 No Content),
                // just copy the stream back and finish without attempting JSON deserialization.
                if (IsFileType(context.Response.ContentType) || newBodyStream.Length == 0 || !IsJsonContentType(context.Response.ContentType))
                {
                    newBodyStream.Seek(0, SeekOrigin.Begin);
                    await newBodyStream.CopyToAsync(originalBodyStream);
                    return;
                }

                var responseBody = await new StreamReader(newBodyStream).ReadToEndAsync();
                
                // Deserialize and then wrap the result
                var responseResult = JsonSerializer.Deserialize<object>(responseBody);
                var wrappedResponse = new Response(responseResult, false, null);
                var wrappedResponseBody = JsonSerializer.Serialize(wrappedResponse);
                
                // --- FIX 3: Clear the old Content-Length header ---
                // The new wrapped response has a different length than the original.
                // Clearing it allows the server to recalculate it or use chunked encoding.
                context.Response.ContentLength = null;
                context.Response.ContentType = "application/json";

                await context.Response.WriteAsync(wrappedResponseBody);
            }
            catch (Exception ex)
            {
                // If an exception occurs, reset the body and let the handler take over.
                context.Response.Body = originalBodyStream;
                await HandleExceptionAsync(context, ex, _logger);
            }
        }

        private static async Task HandleExceptionAsync(HttpContext context, Exception exception, ILogger logger)
        {
            (string Detail, string Title, int StatusCode) details = exception switch
            {
                BadRequestException ex => (ex.Message, "BadRequest", StatusCodes.Status400BadRequest),
                NotFoundException ex => (ex.Message, "NotFound", StatusCodes.Status404NotFound),
                ValidationException ex => (ex.Message, "ValidationError", StatusCodes.Status400BadRequest),
                ConflictException ex => (ex.Message, "Conflict", StatusCodes.Status409Conflict),
                AuthenticationException ex => (ex.Message, "AuthenticationError", StatusCodes.Status401Unauthorized),
                UnauthorizedAccessException ex => (ex.Message, "AuthorizationError", StatusCodes.Status403Forbidden),
                _ => ("An unexpected error occurred. Please try again later.", "InternalServerError", StatusCodes.Status500InternalServerError),
            };

            if (details.StatusCode == StatusCodes.Status500InternalServerError)
            {
                logger.LogError(exception, "Unhandled exception on {Method} {Path}", context.Request.Method, context.Request.Path);
            }

            var extensions = new Dictionary<string, object?>
            {
                { "traceId", context.TraceIdentifier },
            };

            if (exception is ValidationException validationException)
            {
                extensions.Add("ValidationErrors", validationException.Errors);
            }

            var error = new Error(details.Title, details.Detail, details.StatusCode)
            {
                Extensions = extensions,
            };
            
            var errorResponse = new Response(null, true, error);
            var wrappedResponseBody = JsonSerializer.Serialize(errorResponse);
            
            context.Response.ContentType = "application/json";
            context.Response.StatusCode = details.StatusCode;
            await context.Response.WriteAsync(wrappedResponseBody);
        }

        private static bool IsFileType(string? contentType)
        {
            if (string.IsNullOrEmpty(contentType))
                return false;

            // Check for common file content types. This list can be expanded.
            var fileTypes = new List<string>
            {
                "application/pdf",
                "image/jpeg",
                "image/png",
                "image/gif",
                "application/octet-stream"
            };

            return fileTypes.Any(t => contentType.StartsWith(t, StringComparison.OrdinalIgnoreCase));
        }

        private static bool IsJsonContentType(string? contentType)
        {
            if (string.IsNullOrEmpty(contentType))
                return false;

            return contentType.Contains("application/json", StringComparison.OrdinalIgnoreCase)
                || contentType.Contains("+json", StringComparison.OrdinalIgnoreCase);
        }
    }

    public static class WrapResponseMiddlewareExtensions
    {
        public static IApplicationBuilder UseWrapResponseMiddleware(this IApplicationBuilder builder)
        {
            return builder.UseMiddleware<WrapResponseMiddleware>();
        }
    }
}