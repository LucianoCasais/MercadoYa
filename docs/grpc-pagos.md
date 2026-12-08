# MercadoYa — Cobro y devolución por gRPC (payments)

> **Estado:** implementado. Contrato: [`contracts/payments.proto`](../contracts/payments.proto). La devolución (`RefundOrder`) la llaman la cancelación del admin desde la `api` y la SAGA del worker cuando compensa: pedido vencido, rechazo por `PagoNoDisponible` y cobro de un pedido que otro ya había rechazado (sección 4). En el modo de respaldo `Sync`, el checkout de la `api` también cobra y, si payments no responde, pide la devolución.
> **Documentos relacionados:** [`secuencia-checkout-saga.md`](./secuencia-checkout-saga.md) (dónde está el cobro dentro de la SAGA) · [`keycloak.md`](./keycloak.md) (token de servicio) · [`pruebas-de-fallo.md`](./pruebas-de-fallo.md) (Payments caído)

## 1. Diagrama

![Cobro y devolución por gRPC: el worker y la api llaman a payments](./grpc-pagos.svg)

## 2. Por qué gRPC

El cobro y la devolución son llamadas **internas entre servicios**: no las usa el navegador, el contrato es chico y estable, y conviene que esté tipado de punta a punta. gRPC aporta tres cosas:

- **Contrato único** (`payments.proto`): el cliente y el servidor se generan desde el mismo archivo, así que no puede haber diferencias de nombres ni de tipos.
- **HTTP/2 y Protocol Buffers:** mensajes binarios chicos y una conexión que se reutiliza entre llamadas.
- **Códigos de estado estándar** (`UNAVAILABLE`, `INVALID_ARGUMENT`…): quien llama decide con ellos si vale la pena reintentar.

## 3. Contrato

```proto
service Payments {
  rpc ChargeOrder (ChargeOrderRequest) returns (ChargeOrderReply);
  rpc RefundOrder (RefundOrderRequest) returns (RefundOrderReply);
}
message ChargeOrderRequest { string order_id = 1; int64 amount_cents = 2; }
message ChargeOrderReply   { PaymentStatus status = 1; string reason = 2; }   // APROBADO o RECHAZADO (con motivo)
message RefundOrderRequest { string order_id = 1; int64 amount_cents = 2; }   // amount_cents: el total que se cobró
message RefundOrderReply   { RefundStatus status = 1; }                       // REEMBOLSADO o SIN_COBRO
```

`order_id` viaja como texto (GUID) porque Protocol Buffers no tiene tipo GUID. El importe va en centavos, igual que en toda la base.

### 3.1 Cobro (`ChargeOrder`)

| Respuesta de payments | Cuándo | Qué hace el worker |
|---|---|---|
| `APROBADO` | Cobro simulado aprobado | Confirma el pedido |
| `RECHAZADO` | El importe termina en 999 centavos (regla del cobro simulado). También si el pedido ya se devolvió o se anuló: nunca se vuelve a cobrar | Libera el stock y deja el pedido `Rechazado (PagoFallido)` |
| `UNAVAILABLE`, `DEADLINE_EXCEEDED`, `INTERNAL`, `UNKNOWN`, `RESOURCE_EXHAUSTED`, `ABORTED` | Falla transitoria (servicio caído, lento o su base sin responder) | Polly reintenta. Cuenta para el circuit breaker. Si se agotan los intentos: `Rechazado (PagoNoDisponible)` y el stock vuelve |
| `INVALID_ARGUMENT`, `FAILED_PRECONDITION`, `UNAUTHENTICATED`, `PERMISSION_DENIED`, otros | Error de datos o de configuración (no se arregla reintentando) | No reintenta. Lo registra como error y deja el pedido `Rechazado (PagoNoDisponible)` con el stock liberado |

**Motivos del rechazo.** `reason` es un código de una lista cerrada, como el motivo del pedido (`Order.Reason`), no texto libre. Así se traduce cada respuesta al estado final del pedido:

| Respuesta de payments | `reason` | Se guarda en `PaymentRecord` | El pedido queda |
|---|---|---|---|
| `RECHAZADO` | `ImporteRechazado` (la regla del 999) | `Rechazado` con ese motivo (`CHECK`: es el único motivo que se guarda, y solo en los rechazos) | `Rechazado (PagoFallido)` |
| `RECHAZADO` | `CobroReembolsado` (el cobro ya se devolvió) | Nada nuevo: sigue `Reembolsado` | `Rechazado (PagoFallido)` si todavía estaba Pendiente |
| `RECHAZADO` | `PedidoAnulado` (se pidió la devolución antes de cobrar) | Nada nuevo: sigue `Anulado` | `Rechazado (PagoFallido)` si todavía estaba Pendiente |
| `UNAVAILABLE` u otro error, después de los reintentos | — | Nada | `Rechazado (PagoNoDisponible)` |

Cualquier `RECHAZADO` termina en `PagoFallido`: para el pedido importa que el cobro no se hizo, no la causa. La causa queda en payments y en los logs.

### 3.2 Devolución (`RefundOrder`)

Devuelve el cobro de un pedido que se cancela o que vence. Es siempre por el total: `amount_cents` tiene que ser el importe cobrado.

| Situación del pedido en payments | Respuesta | Qué queda guardado |
|---|---|---|
| Cobro `Aprobado` | `REEMBOLSADO` | Pasa a `Reembolsado`, con la fecha en `RefundedAt` |
| Ya `Reembolsado` (devolución repetida) | `REEMBOLSADO` | Nada cambia: nunca se devuelve dos veces |
| Cobro `Rechazado` | `SIN_COBRO` | Nada cambia: no se había cobrado |
| Todavía sin cobro | `SIN_COBRO` | Se guarda `Anulado`: un `ChargeOrder` posterior del mismo pedido responde `RECHAZADO` con motivo `PedidoAnulado` |
| Otro importe que el cobrado | `FAILED_PRECONDITION` | Nada cambia |

Los demás errores (`INVALID_ARGUMENT`, `UNAVAILABLE`, `UNAUTHENTICATED`, `PERMISSION_DENIED`) son los mismos que en el cobro.

**Por qué existe `Anulado`.** Un pedido Pendiente que vence puede devolverse mientras un worker atrasado todavía lo está cobrando. Si la devolución llegara primero y no dejara rastro, ese cobro entraría después y el cliente quedaría cobrado por un pedido rechazado. Con el registro `Anulado`, el cobro atrasado lo encuentra y se rechaza. Si en cambio el cobro gana, la devolución lo encuentra `Aprobado` y lo devuelve. En ningún orden el pedido queda cobrado.

## 4. Del lado del cliente

| Operación | Puerto | Cadena | Quién la usa |
|---|---|---|---|
| Cobro | `IPaymentGateway` | `ResilientPaymentGateway` (Polly) → `GrpcPaymentGateway` → canal gRPC | La SAGA del worker (`OrderSagaProcessor`) y, en modo `Sync`, el checkout de la `api` (`CheckoutService`) |
| Devolución | `IPaymentRefunds` | `ResilientPaymentRefunds` (Polly) → `GrpcPaymentGateway` → canal gRPC | La cancelación del admin (en la `api`) y la SAGA del worker: pedido vencido, rechazo por `PagoNoDisponible` (por si el cobro se aplicó y la respuesta no llegó) y el worker que cobró un pedido que otro ya había rechazado. En modo `Sync`, también el checkout de la `api` cuando payments no responde al cobro |

La devolución tiene su propio puerto porque no es parte de la compra: así los dobles de prueba del cobro no cambian. `GrpcPaymentGateway` implementa los dos.

1. **Token de servicio:** `ServiceTokenProvider` pide a Keycloak un token del client `orders-worker` con *client credentials* y lo guarda en memoria. Lo renueva 30 s antes de que venza (los tokens duran 5 minutos). Si Keycloak falla por algo pasajero, repite el pedido hasta 3 veces (ver [`keycloak.md`](./keycloak.md), sección 4.2).
2. **Metadata de cada llamada:**
   - `authorization: Bearer <token>`.
   - `x-correlation-id`: lo agrega `CorrelationIdHandler`. Es el mismo id que llegó en el mensaje de RabbitMQ, así que el cobro aparece en los logs con el id de la compra.
3. **Resiliencia (Polly):** la pipeline se crea una vez y la comparten el cobro y la devolución, así el circuit breaker ve todas las llamadas a payments. Va de afuera hacia adentro:

   | Capa | Configuración |
   |---|---|
   | Reintentos | 3, con backoff exponencial y jitter (~0,5 s, ~1 s y ~2 s) |
   | Circuit breaker | Se abre si fallan el 50 % de las llamadas (con al menos 5 en 30 s) y queda abierto 30 s. Mientras está abierto, las llamadas fallan al instante sin esperar timeouts |
   | Timeout | 5 s por intento |

   El canal está configurado con `ThrowOperationCanceledOnCancellation`. Así, un timeout de Polly llega como su propia excepción y no como `RpcException(Cancelled)`. Por eso se reintenta y cuenta para el breaker.

   También se acota a 5 s la espera del canal entre dos intentos de reconectarse (`MaxReconnectBackoff`; la librería la deja crecer hasta 120 s). Sin ese tope, tras una caída larga de payments el canal seguía fallando con `Error connecting to subchannel` aunque payments ya estuviera arriba: el 04/12, con payments apagado unos 4 minutos, un worker rechazó por `PagoNoDisponible` un pedido hecho 42 s después de que payments volvió. Con el tope, la misma prueba dio 6 de 6 pedidos `Confirmado` a los 35 s de la vuelta y ningún error de conexión. Lo controla `GrpcPaymentGatewayCodesTests.AddGrpcPaymentGateway_limita_la_espera_para_reconectarse_a_Payments`.
4. **Resultado de la devolución:** `REEMBOLSADO` → `Refunded`; `SIN_COBRO` → `NothingCharged`. Si payments no responde tras los reintentos, o responde un error que no se arregla reintentando, devuelve `Unavailable`: quien llama no da por cancelado el pedido y pide reintentar. Repetir la devolución es seguro.
5. **Registro:** `AddGrpcPaymentGateway` registra los dos puertos y lo llaman el worker y la API (en el `Program.cs` de cada una). La API usa `Payments:GrpcUrl` (en Docker, `Payments__GrpcUrl` del compose) y las mismas credenciales de `orders-worker` con las que ya se llama a sí misma para el stock. Con el cliente real en la API, el modo `Sync` del checkout también cobra por gRPC y deja de usar el cobro simulado en memoria.
6. **Dirección:** `Payments:GrpcUrl`: `http://localhost:5003` con `dotnet run` y `http://payments:8081` en Docker.

## 5. Del lado de payments (servidor)

| Paso | Componente | Qué hace |
|---|---|---|
| 1 | Kestrel | gRPC sobre HTTP/2 en `:5003` (local) u `:8081` (Docker). Los health checks van por HTTP/1.1 en otro puerto: `:5004` local, `:8080` en Docker |
| 2 | Autenticación JWT (`AddKeycloakAuth`) | Valida firma, issuer, audience y vencimiento. La policy `Worker` exige `azp = orders-worker`: un usuario, aunque sea admin, recibe `PERMISSION_DENIED` |
| 3 | `PaymentsService` | En las dos operaciones valida que `order_id` sea un GUID y que `amount_cents > 0` (si no, `INVALID_ARGUMENT`). Traduce los errores a códigos gRPC: base caída → `UNAVAILABLE`; otro importe → `FAILED_PRECONDITION` |
| 4 | `PaymentProcessor` | Cobra y devuelve de forma **idempotente por pedido**, como se explica abajo |
| 5 | Base `payments` | Tabla `PaymentRecord` con `OrderId` único. Es la base propia del servicio (*base de datos por servicio*): nadie más la lee |

Estados de `PaymentRecord` (un registro por pedido):

| `Status` | Significado |
|---|---|
| `Aprobado` | Cobro aprobado: la plata está cobrada |
| `Rechazado` | Cobro rechazado por la regla del cobro simulado: no se cobró nada |
| `Reembolsado` | Cobro aprobado que después se devolvió. `RefundedAt` guarda cuándo (la base exige que tenga fecha solo en este estado) |
| `Anulado` | Se pidió la devolución antes de que existiera el cobro: un cobro posterior se rechaza |

Cómo funciona la idempotencia:

- **Primer cobro:** se decide con la regla y se guarda.
- **Repetición del mismo cobro** (reintento de Polly o mensaje entregado dos veces): devuelve el resultado guardado sin cobrar de nuevo.
- **Dos cobros simultáneos del mismo pedido:** el índice único deja pasar uno solo y el otro devuelve el del ganador.
- **Devolución:** un `UPDATE` condicional pasa el cobro de `Aprobado` a `Reembolsado`. De dos devoluciones simultáneas, solo una cambia la fila; la otra ve el pedido ya devuelto y responde lo mismo.
- **Cobro y devolución a la vez sin registro previo:** los dos intentan insertar y el índice único deja pasar uno. Si gana el cobro, la devolución lo encuentra `Aprobado` y lo devuelve; si gana la anulación, el cobro la encuentra y se rechaza.

**Regla del cobro simulado** (el acta excluye pasarelas reales): se rechaza el importe cuyo resto por 1000 sea 999 centavos, por ejemplo un producto de $ 9,99. El resto se aprueba.

### 5.1 Diccionario de `PaymentRecord` y transiciones

Tabla de la base `payments` ([`infra/postgres/init/04-payments-schema.sql`](../infra/postgres/init/04-payments-schema.sql)). La convención de nombres está en [`base-de-datos.md`](./base-de-datos.md), sección 3.

| Columna | Tipo | Nulo | Reglas en la base | Qué guarda |
|---|---|---|---|---|
| `Id` | `uuid` | No | Clave primaria; la genera Payments al guardar | Identificador del registro |
| `OrderId` | `uuid` | No | Único: un registro por pedido. Sin clave foránea: el pedido está en otra base | Pedido |
| `AmountCents` | `bigint` | No | Mayor que 0 | Importe del pedido, en centavos: el del cobro, o el de la devolución si se anuló antes de cobrar |
| `Status` | `varchar(12)` | No | `Aprobado`, `Rechazado`, `Reembolsado` o `Anulado` | Estado (tabla de arriba) |
| `Reason` | `varchar(20)` | Sí | Solo `ImporteRechazado`, y si y solo si `Status = 'Rechazado'` | Motivo del rechazo: un código de una lista cerrada, no texto libre |
| `CreatedAt` | `timestamptz` | No | Por defecto `now()` | Cuándo se registró el cobro o la anulación |
| `RefundedAt` | `timestamptz` | Sí | Si y solo si `Status = 'Reembolsado'` | Cuándo se devolvió el cobro |

| De | A | Qué lo provoca |
|---|---|---|
| — | `Aprobado` | `ChargeOrder` con un importe que no termina en 999 centavos |
| — | `Rechazado` | `ChargeOrder` con un importe terminado en 999 centavos (motivo `ImporteRechazado`) |
| — | `Anulado` | `RefundOrder` antes de que exista el cobro |
| `Aprobado` | `Reembolsado` | `RefundOrder`: cancelación del admin o compensación de la SAGA |

`Rechazado`, `Reembolsado` y `Anulado` son finales. Un `ChargeOrder` posterior del mismo pedido responde `RECHAZADO` (`CobroReembolsado` o `PedidoAnulado`) sin cambiar el registro, y repetir una devolución no cambia nada (sección 3.2).

### 5.2 Preparación al arrancar

Lo primero que hace un servicio recién arrancado es lo más caro: armar el modelo de EF Core, abrir la conexión a la base y bajar las claves de Keycloak para validar el token. Antes lo pagaba el primer cobro. El 05/12 esa primera llamada llegó a tardar 5,6 s, más que los 5 s del timeout por intento (sección 4), y una compra salió `PagoNoDisponible` con Payments sano. Desde el 07/12 lo hace `PaymentsWarmup` al arrancar:

| Situación | Qué pasa |
|---|---|
| Arranque normal | Se prepara **antes** de que Kestrel empiece a escuchar (tarda alrededor de 1,3 s). El primer cobro ya encuentra todo listo |
| Keycloak o la base no responden | El intento se corta a los 10 s como máximo. El servicio arranca igual, pero sin estar listo: `/health/live` responde 200 y `/health/ready` 503, con el check `payments-warmup` en `Unhealthy`. El log dice qué dependencia falta |
| La dependencia vuelve | La preparación se repite cada 3 s en segundo plano y, cuando sale bien, `/health/ready` pasa a 200. No hay que reiniciar nada |

- **Qué ejecuta en la base:** las mismas consultas que un cobro y una devolución (buscar, insertar y actualizar), sobre un pedido que no existe y dentro de una transacción que siempre se deshace. No queda ningún registro en `PaymentRecord`.
- **Por qué importa el 503:** en Docker Compose el worker espera a que Payments esté `healthy`, así que con `docker compose up` no le manda cobros hasta que terminó de prepararse.
- **Qué no resuelve:** mientras Payments está apagado o arrancando, los cobros siguen dependiendo de los reintentos y del circuit breaker (sección 4).

| Primera llamada después de arrancar (07/12, medida desde el host) | Antes | Con la preparación |
|---|---|---|
| Reiniciando solo Payments (5 veces) | 1,07 a 1,28 s | 0,14 a 0,16 s |
| Deteniendo y arrancando todo el sistema (2 veces) | No se midió con este método (el 05/12, en los logs: 3,2 a 5,6 s) | 0,16 y 0,21 s |

## 6. Cómo probarlo

| Qué | Cómo |
|---|---|
| Contrato, autenticación e idempotencia | `PaymentsGrpcTests`, con un servidor real y PostgreSQL descartable. Cubre: cobro y repetición, importe terminado en 999, datos inválidos, otro importe, base caída, y tokens ausentes, vencidos, de otro client, de otro emisor, de otra audiencia o firmados con otra clave. De la devolución: devolución y repetición, sin cobro (y el cobro posterior rechazado), cobro rechazado, otro importe, datos inválidos, sin token o de otro client, y base caída |
| Preparación al arrancar | `PaymentsWarmupTests`: queda listo sin dejar registros, se prepara antes que el servidor, el primer cobro no vuelve a pedir las claves, y arranca sin estar listo si Keycloak está caído o no contesta (y se recupera solo) o si falta la base |
| Reglas de cobro y devolución contra la base | `PaymentProcessorTests`: estados y fechas guardados, devolver dos veces, cobrar un pedido devuelto, 20 devoluciones simultáneas (devuelve una sola) y `Cobro_y_devolucion_simultaneos_nunca_dejan_la_plata_cobrada`, que repite 40 veces un cobro y una devolución simultáneos con distinto orden de llegada |
| Traducción de códigos y resiliencia | `GrpcPaymentGatewayTests` (cliente real contra el servidor, también para la devolución) y `ResilienceTests`: reintentos, timeout por intento, breaker que se abre y se cierra, y errores que no se reintentan |
| Con el sistema levantado | Comprar un producto de $ 9,99 → `Rechazado (PagoFallido)`. Con `docker compose stop payments` → `Rechazado (PagoNoDisponible)` y el stock vuelve (checklist E2E, puntos 5 y 11) |
| Seguir un cobro en los logs | `docker compose logs worker payments` y buscar el `X-Correlation-Id` de la compra (checklist E2E, punto 15) |
