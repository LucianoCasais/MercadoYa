# MercadoYa — Cobro por gRPC (worker → payments)

> **Estado:** implementado. Contrato: [`contracts/payments.proto`](../contracts/payments.proto).
> **Documentos relacionados:** [`secuencia-checkout-saga.md`](./secuencia-checkout-saga.md) (dónde está el cobro dentro de la SAGA) · [`keycloak.md`](./keycloak.md) (token de servicio) · [`pruebas-de-fallo.md`](./pruebas-de-fallo.md) (Payments caído)

## 1. Diagrama

![Cobro por gRPC entre el worker y payments](./grpc-pagos.svg)

## 2. Por qué gRPC

El cobro es una llamada **interna entre servicios**: no la usa el navegador, el contrato es chico y estable, y conviene que esté tipado de punta a punta. gRPC aporta tres cosas:

- **Contrato único** (`payments.proto`): el cliente del worker y el servidor de payments se generan desde el mismo archivo, así que no puede haber diferencias de nombres ni de tipos.
- **HTTP/2 y Protocol Buffers:** mensajes binarios chicos y una conexión que se reutiliza entre cobros.
- **Códigos de estado estándar** (`UNAVAILABLE`, `INVALID_ARGUMENT`…): el worker decide con ellos si vale la pena reintentar.

## 3. Contrato

```proto
service Payments {
  rpc ChargeOrder (ChargeOrderRequest) returns (ChargeOrderReply);
}
message ChargeOrderRequest { string order_id = 1; int64 amount_cents = 2; }
message ChargeOrderReply   { PaymentStatus status = 1; string reason = 2; }   // APROBADO o RECHAZADO
```

`order_id` viaja como texto (GUID) porque Protocol Buffers no tiene tipo GUID. El importe va en centavos, igual que en toda la base.

| Respuesta de payments | Cuándo | Qué hace el worker |
|---|---|---|
| `APROBADO` | Cobro simulado aprobado | Confirma el pedido |
| `RECHAZADO` | El importe termina en 999 centavos (regla del cobro simulado) | Libera el stock y deja el pedido `Rechazado (PagoFallido)` |
| `UNAVAILABLE`, `DEADLINE_EXCEEDED`, `INTERNAL`, `UNKNOWN`, `RESOURCE_EXHAUSTED`, `ABORTED` | Falla transitoria (servicio caído, lento o su base sin responder) | Polly reintenta. Cuenta para el circuit breaker. Si se agotan los intentos: `Rechazado (PagoNoDisponible)` y el stock vuelve |
| `INVALID_ARGUMENT`, `FAILED_PRECONDITION`, `UNAUTHENTICATED`, `PERMISSION_DENIED`, otros | Error de datos o de configuración (no se arregla reintentando) | No reintenta. Lo registra como error y deja el pedido `Rechazado (PagoNoDisponible)` con el stock liberado |

## 4. Del lado del worker (cliente)

La cadena es `OrderSagaProcessor` → `ResilientPaymentGateway` (Polly) → `GrpcPaymentGateway` → canal gRPC.

1. **Token de servicio:** `ServiceTokenProvider` pide a Keycloak un token del client `orders-worker` con *client credentials* y lo guarda en memoria. Lo renueva 30 s antes de que venza (los tokens duran 5 minutos).
2. **Metadata de cada llamada:**
   - `authorization: Bearer <token>`.
   - `x-correlation-id`: lo agrega `CorrelationIdHandler`. Es el mismo id que llegó en el mensaje de RabbitMQ, así que el cobro aparece en los logs con el id de la compra.
3. **Resiliencia (Polly):** la pipeline se crea una vez y la comparten todos los cobros. Va de afuera hacia adentro:

   | Capa | Configuración |
   |---|---|
   | Reintentos | 3, con backoff exponencial y jitter (~0,5 s, ~1 s y ~2 s) |
   | Circuit breaker | Se abre si fallan el 50 % de las llamadas (con al menos 5 en 30 s) y queda abierto 30 s. Mientras está abierto, los cobros fallan al instante sin esperar timeouts |
   | Timeout | 5 s por intento |

   El canal está configurado con `ThrowOperationCanceledOnCancellation`. Así, un timeout de Polly llega como su propia excepción y no como `RpcException(Cancelled)`. Por eso se reintenta y cuenta para el breaker.
4. **Dirección:** `Payments:GrpcUrl`: `http://localhost:5003` con `dotnet run` y `http://payments:8081` en Docker.

## 5. Del lado de payments (servidor)

| Paso | Componente | Qué hace |
|---|---|---|
| 1 | Kestrel | gRPC sobre HTTP/2 en `:5003` (local) u `:8081` (Docker). Los health checks van por HTTP/1.1 en otro puerto: `:5004` local, `:8080` en Docker |
| 2 | Autenticación JWT (`AddKeycloakAuth`) | Valida firma, issuer y audience. La policy `Worker` exige `azp = orders-worker`: un usuario, aunque sea admin, recibe `PERMISSION_DENIED` |
| 3 | `PaymentsService` | Valida que `order_id` sea un GUID y que `amount_cents > 0` (si no, `INVALID_ARGUMENT`). Traduce los errores a códigos gRPC: base caída → `UNAVAILABLE`; mismo pedido con otro importe → `FAILED_PRECONDITION` |
| 4 | `PaymentProcessor` | Cobra de forma **idempotente por pedido**, como se explica abajo |
| 5 | Base `payments` | Tabla `PaymentRecord` con `OrderId` único. Es la base propia del servicio (*base de datos por servicio*): nadie más la lee |

Cómo funciona la idempotencia del cobro:

- **Primer cobro:** se decide con la regla y se guarda.
- **Repetición del mismo pedido** (reintento de Polly o mensaje entregado dos veces): devuelve el resultado guardado sin cobrar de nuevo.
- **Dos cobros simultáneos del mismo pedido:** el índice único deja pasar uno solo y el otro devuelve el del ganador.

**Regla del cobro simulado** (el acta excluye pasarelas reales): se rechaza el importe cuyo resto por 1000 sea 999 centavos, por ejemplo un producto de $ 9,99. El resto se aprueba.

## 6. Cómo probarlo

| Qué | Cómo |
|---|---|
| Contrato, autenticación e idempotencia | `PaymentsGrpcTests`, con un servidor real y PostgreSQL descartable. Cubre: cobro y repetición, importe terminado en 999, datos inválidos, otro importe, base caída, y tokens ausentes, vencidos, de otro client, de otro emisor, de otra audiencia o firmados con otra clave |
| Traducción de códigos y resiliencia | `GrpcPaymentGatewayTests` (cliente real contra el servidor) y `ResilienceTests`: reintentos, timeout por intento, breaker que se abre y se cierra, y errores que no se reintentan |
| Con el sistema levantado | Comprar un producto de $ 9,99 → `Rechazado (PagoFallido)`. Con `docker compose stop payments` → `Rechazado (PagoNoDisponible)` y el stock vuelve (checklist E2E, puntos 5 y 11) |
| Seguir un cobro en los logs | `docker compose logs worker payments` y buscar el `X-Correlation-Id` de la compra (checklist E2E, punto 15) |
