using InfraOrgIt.Api.BuildingBlocks.Http;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using MySql.Data.MySqlClient;

namespace InfraOrgIt.Api.BuildingBlocks.Errors;

public sealed class ApiExceptionHandler(ILogger<ApiExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception, CancellationToken cancellationToken)
    {
        SecurityHeaders.Apply(context.Response, spa: false);

        if (exception is BadHttpRequestException badRequest)
        {
            logger.LogWarning("ApiException {Code} ({Status})",
                "bad_request", badRequest.StatusCode);
            await WriteAsync(context, badRequest.StatusCode, "bad_request",
                "Richiesta non valida.");
            return true;
        }

        if (exception is OperationCanceledException &&
            context.RequestAborted.IsCancellationRequested)
            return true;

        if (exception is DbUpdateConcurrencyException)
        {
            await WriteAsync(context, StatusCodes.Status409Conflict, "concurrent_update",
                "La risorsa è stata modificata da un altro utente: ricaricare e riprovare.");
            return true;
        }

        if (exception is DbUpdateException dbUpdate && IsDuplicateEntry(dbUpdate))
        {
            logger.LogWarning("Violazione di un vincolo di unicità");
            await WriteAsync(context, StatusCodes.Status409Conflict, "conflict",
                "Esiste già una risorsa con questi valori.");
            return true;
        }

        if (exception is DbUpdateException foreignKey && IsForeignKeyViolation(foreignKey))
        {
            logger.LogWarning("Violazione di un vincolo di chiave esterna");
            await WriteAsync(context, StatusCodes.Status409Conflict, "conflict",
                "La risorsa è usata da altri dati: rimuoverli prima.");
            return true;
        }

        if (exception is not ApiException api)
        {
            logger.LogError(exception, "Eccezione non gestita");
            await WriteAsync(context, StatusCodes.Status500InternalServerError,
                "internal_error", "Errore interno del server.");
            return true;
        }

        if (api.StatusCode >= 500)
            logger.LogWarning(api, "ApiException {Code} ({Status})", api.Code, api.StatusCode);
        else
            logger.LogWarning("ApiException {Code} ({Status}): {Message}",
                api.Code, api.StatusCode, api.Message);
        await WriteAsync(context, api.StatusCode, api.Code, api.Message);
        return true;
    }

    private static Task WriteAsync(HttpContext context, int statusCode, string code, string detail) =>
        Results.Problem(
                statusCode: statusCode,
                title: statusCode >= 500 ? "Errore interno" : "Richiesta non valida",
                detail: detail,
                extensions: new Dictionary<string, object?> { ["code"] = code })
            .ExecuteAsync(context);

    private static bool IsDuplicateEntry(DbUpdateException exception) =>
        HasMySqlError(exception, 1062) ||
        exception.ToString().Contains("Duplicate entry", StringComparison.OrdinalIgnoreCase);

    private static bool IsForeignKeyViolation(DbUpdateException exception) =>
        HasMySqlError(exception, 1451) ||
        HasMySqlError(exception, 1452) ||
        exception.ToString().Contains("foreign key constraint", StringComparison.OrdinalIgnoreCase);

    private static bool HasMySqlError(Exception? exception, int number) =>
        exception switch
        {
            MySqlException mysql => mysql.Number == number || HasMySqlError(mysql.InnerException, number),
            null => false,
            _ => HasMySqlError(exception.InnerException, number)
        };
}
