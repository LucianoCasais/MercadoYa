using MercadoYa.Modules.Pedidos;
using MercadoYa.Shared;
using MercadoYa.Worker;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddMercadoYaLogging(builder.Configuration, "worker");

// Pedidos: EF Core + OrderSagaProcessor + ISagaOrderStore (con FAKES de stock y pago; las dos lineas siguientes los reemplazan).
builder.Services.AddPedidosModule(builder.Configuration.GetConnectionString("Pedidos")!);

// Stock real: HTTP a /internal/v1/stock/** de la API con el token de servicio de orders-worker (Keycloak client credentials),
// protegido con Polly (timeout de 5 s, 3 reintentos con backoff y jitter, circuit breaker; ver Resilience.cs).
builder.Services.AddStockHttpClient(builder.Configuration, resilient: true);

// Pagos REAL: gRPC a Payments.ChargeOrder (Payments:GrpcUrl) con el mismo token de servicio de orders-worker,
// protegido con el mismo pipeline Polly (ver GrpcPaymentGateway.cs y Resilience.cs).
builder.Services.AddGrpcPaymentGateway(builder.Configuration);

builder.Services.AddSingleton(RabbitMqOptions.From(builder.Configuration));
builder.Services.AddHostedService<OrderSagaWorker>();

// Pedidos Pendiente: el barredor vuelve a publicar los que nadie proceso (la API pudo caer entre guardar y publicar) y la SAGA
// vence a los 15 min los que siguen sin resolverse. Plazos en Orders:* (ver PendingOrderPolicy).
builder.Services.AddSingleton(PendingOrderPolicy.From(builder.Configuration));
builder.Services.AddSingleton<IOrderPublisher, RabbitOrderPublisher>();
builder.Services.AddHostedService<PendingOrderSweeper>();

// Cancelaciones del admin con el stock sin liberar (Inventario no respondio despues de devolver el cobro): el barredor lo libera cuando vuelve.
builder.Services.AddHostedService<PendingStockReleaseSweeper>();

builder.Build().Run();
