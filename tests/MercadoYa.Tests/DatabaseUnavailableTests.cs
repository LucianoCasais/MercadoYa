using System.Net.Sockets;
using MercadoYa.Api;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace MercadoYa.Tests;

/// Con PostgreSQL caido la API responde 503 (con Retry-After), no un 500 generico. Sin Docker: no necesita base.
public class DatabaseUnavailableTests
{
    private static readonly NpgsqlException ConnectionRefused = new("Failed to connect to 127.0.0.1:5432", new SocketException(111));

    [Fact]
    public void Una_conexion_rechazada_es_base_no_disponible() =>
        Assert.True(DatabaseUnavailableHandler.IsDatabaseUnavailable(ConnectionRefused));

    [Fact]
    public void El_error_de_conexion_envuelto_por_otra_excepcion_tambien_cuenta() =>
        Assert.True(DatabaseUnavailableHandler.IsDatabaseUnavailable(new InvalidOperationException("Error al guardar", ConnectionRefused)));

    [Fact]
    public void Un_timeout_es_base_no_disponible() =>
        Assert.True(DatabaseUnavailableHandler.IsDatabaseUnavailable(new TimeoutException()));

    [Fact]
    public void Un_error_de_logica_no_es_base_no_disponible()
    {
        Assert.False(DatabaseUnavailableHandler.IsDatabaseUnavailable(new InvalidOperationException("otro error")));
        Assert.False(DatabaseUnavailableHandler.IsDatabaseUnavailable(null));
    }

    [Fact]
    public async Task El_manejador_responde_503_con_ProblemDetails_y_Retry_After()
    {
        await using var sp = new ServiceCollection().AddLogging().AddProblemDetails().BuildServiceProvider();
        var handler = new DatabaseUnavailableHandler(sp.GetRequiredService<IProblemDetailsService>(), NullLogger<DatabaseUnavailableHandler>.Instance);
        var ctx = new DefaultHttpContext { RequestServices = sp };
        ctx.Response.Body = new MemoryStream();
        ctx.Request.Method = "POST";
        ctx.Request.Path = "/api/v1/orders";

        var handled = await handler.TryHandleAsync(ctx, ConnectionRefused, CancellationToken.None);

        Assert.True(handled);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, ctx.Response.StatusCode);
        Assert.Equal(DatabaseUnavailableHandler.RetryAfterSeconds.ToString(), ctx.Response.Headers.RetryAfter.ToString());
        ctx.Response.Body.Position = 0;
        var body = await new StreamReader(ctx.Response.Body).ReadToEndAsync();
        Assert.Contains("\"status\":503", body);
        Assert.Contains("Servicio no disponible", body);
    }

    [Fact]
    public async Task El_manejador_deja_pasar_las_demas_excepciones()
    {
        await using var sp = new ServiceCollection().AddLogging().AddProblemDetails().BuildServiceProvider();
        var handler = new DatabaseUnavailableHandler(sp.GetRequiredService<IProblemDetailsService>(), NullLogger<DatabaseUnavailableHandler>.Instance);
        var ctx = new DefaultHttpContext { RequestServices = sp };

        Assert.False(await handler.TryHandleAsync(ctx, new InvalidOperationException("otro"), CancellationToken.None));
    }
}
