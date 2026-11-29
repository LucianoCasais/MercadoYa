using System.Net.Sockets;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace MercadoYa.Api;

/// Si la base de datos no responde (PostgreSQL caido, reiniciandose o sin conexiones libres) la API contesta 503 con
/// ProblemDetails y Retry-After, no un 500 generico: es una falla transitoria del servicio, no un error del pedido ni del cliente.
/// Cualquier otra excepcion no se toca y sigue como 500 (la atiende el manejador por defecto de UseExceptionHandler).
public sealed class DatabaseUnavailableHandler(IProblemDetailsService problems, ILogger<DatabaseUnavailableHandler> logger) : IExceptionHandler
{
    /// Segundos que sugiere Retry-After.
    public const int RetryAfterSeconds = 5;

    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception, CancellationToken ct)
    {
        if (!IsDatabaseUnavailable(exception)) return false;

        logger.LogError(exception, "La base de datos no esta disponible: {Method} {Path} responde 503", context.Request.Method, context.Request.Path);
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        context.Response.Headers.RetryAfter = RetryAfterSeconds.ToString();
        return await problems.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = context,
            Exception = exception,
            ProblemDetails =
            {
                Status = StatusCodes.Status503ServiceUnavailable,
                Title = "Servicio no disponible",
                Detail = "No pudimos acceder a la base de datos. Probá de nuevo en unos minutos.",
            },
        });
    }

    /// Recorre la cadena de excepciones internas (EF y Npgsql envuelven el error de conexion). Un PostgresException es una respuesta
    /// del servidor: solo cuenta si es de conexion o de apagado/arranque (clase 08, 57P01 a 57P03) o de demasiadas conexiones (53300);
    /// una violacion de clave o un error de SQL sigue siendo un 500.
    public static bool IsDatabaseUnavailable(Exception? exception)
    {
        for (var e = exception; e is not null; e = e.InnerException)
        {
            switch (e)
            {
                case PostgresException pg:
                    return pg.SqlState.StartsWith("08", StringComparison.Ordinal) || pg.SqlState is "57P01" or "57P02" or "57P03" or "53300";
                case NpgsqlException:   // sin respuesta del servidor: conexion rechazada o cortada, timeout del comando o del pool
                case SocketException:
                case TimeoutException:
                    return true;
            }
        }
        return false;
    }
}
