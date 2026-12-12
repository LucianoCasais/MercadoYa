# MercadoYa — Contratos entre módulos y servicios

> **Estado:** implementado. Los contratos viven en [`contracts/`](../contracts/). Si el código se aparta de uno de ellos, falla la compilación o un test.
> **Documentos relacionados:** [`grpc-pagos.md`](./grpc-pagos.md) (detalle del cobro y la devolución) · [`mensajeria.md`](./mensajeria.md) (cola y mensaje) · [`arquitectura-general.md`](./arquitectura-general.md)

Pagos y Procesamiento de pedidos dependen uno del otro, igual que Procesamiento de pedidos e Inventario. Este documento reúne lo que se mandan entre sí, quién define cada contrato y qué lo mantiene igual en las dos puntas.

## 1. Resumen

| Contrato | Archivo | Quién llama → quién responde | Responsables | Qué impide que las dos puntas se separen |
|---|---|---|---|---|
| Cobro y devolución por gRPC (`payments.v1`) | `contracts/payments.proto` | Worker (SAGA) y `api` (cancelación del admin; en modo `Sync`, también la compra) → `payments` | Luciano (servidor, Pagos) y Diego (cliente, Procesamiento de pedidos) | El cliente y el servidor se generan del mismo archivo en cada compilación |
| Mensaje `OrderRequested` | `contracts/order-requested.json` | `api` publica al crear el pedido, y el barredor del worker lo vuelve a publicar si sigue `Pendiente` a los 2 min → worker consume, por la cola `orders` | Diego (los dos lados) | Un solo tipo de C# para publicar y leer, y un test que compara sus nombres con el archivo |
| Endpoints internos de stock (`/internal/v1/stock/**`) | `contracts/openapi-v1.json` | Worker (SAGA) y `api` (cancelación del admin; en modo `Sync`, también la compra) → Inventario | Luciano (Inventario) y Diego (cliente, `HttpStockClient`) | Tests del cliente y del servidor, y el control del archivo contra la API levantada |
| API REST pública y de administración (`/api/v1/**`) | `contracts/openapi-v1.json` | Web, Postman → `api` | Los dos | `python tests/e2e/exportar_openapi.py --check` y `SwaggerTests` |

## 2. Cobro y devolución por gRPC (`payments.v1`)

```proto
package payments.v1;
service Payments {
  rpc ChargeOrder (ChargeOrderRequest) returns (ChargeOrderReply);   // order_id, amount_cents -> APROBADO | RECHAZADO + reason
  rpc RefundOrder (RefundOrderRequest) returns (RefundOrderReply);   // order_id, amount_cents -> REEMBOLSADO | SIN_COBRO
}
```

- **Una sola definición, compilada por los dos lados.** `MercadoYa.Payments.csproj` genera el servidor (`<Protobuf … GrpcServices="Server" />`) y `MercadoYa.Modules.Pedidos.csproj` genera el cliente (`GrpcServices="Client"`), los dos desde `contracts/payments.proto`. No hay copias: si el contrato cambia, el código que no lo sigue no compila.
- **Qué incluye además de los mensajes:**
  - **Errores:** `INVALID_ARGUMENT`, `FAILED_PRECONDITION`, `UNAVAILABLE`, `UNAUTHENTICATED` y `PERMISSION_DENIED`, escritos en el propio `.proto`. Quien llama decide con ellos si reintenta.
  - **Idempotencia:** repetir una llamada nunca cobra ni devuelve dos veces.
  - **Acceso:** solo un token de Keycloak del client `orders-worker`.
  - **Motivos del rechazo:** lista cerrada (`ImporteRechazado`, `CobroReembolsado`, `PedidoAnulado`).
- **Cómo se traduce cada respuesta al estado del pedido:** [`grpc-pagos.md`](./grpc-pagos.md), secciones 3.1 y 3.2.
- **Tests:**
  - `PaymentsGrpcTests`: servidor real con PostgreSQL. Cubre el contrato, la autenticación y la idempotencia.
  - `GrpcPaymentGatewayTests`: el cliente real contra el servidor real. Comprueba cómo se traduce cada código.
  - `GrpcPaymentGatewayCodesTests` (en el mismo archivo): qué códigos se reintentan y la espera máxima para reconectarse a Payments.

## 3. Mensaje `OrderRequested` (cola `orders`)

| Qué | Valor |
|---|---|
| Exchange, routing key y cola | Exchange `orders` (`direct`), routing key `order.requested`, cola `orders` (quorum) |
| Formato | JSON en camelCase |
| Campos | `orderId` (GUID), `userId` (`sub` de Keycloak), `items` (`productId`, `quantity`) y `totalCents` |
| Propiedades del mensaje | Persistente, `content-type: application/json`, `message-id` = `orderId`, `correlation-id` y header `X-Correlation-Id` |
| Definición en el código | `OrderRequested` y `OrderItemMessage` en `src/MercadoYa.Shared/Contracts.cs`: el mismo tipo para publicar (`api` y barredor del worker) y para leer (worker) |
| Ejemplo | `contracts/order-requested.json` |

- **Tests del contrato** (`CheckoutAsyncTests`):
  - `OrderRequested_usa_los_mismos_nombres_que_contracts_order_requested_json`: compara los nombres del mensaje que se publica con los del archivo.
  - `OrderRequested_se_serializa_con_los_campos_del_contrato`.
  - `OrderRequested_ida_y_vuelta`.
- **Qué usa el worker:** solo el `orderId`. Relee el pedido de la base y toma de ahí los ítems y el total ([`mensajeria.md`](./mensajeria.md), sección 3). Así un mensaje viejo o alterado no cambia lo que se reserva ni lo que se cobra.
- **Mensaje que no se puede leer** (JSON roto, sin `orderId` o de un pedido que no existe): va directo a `orders.dead`, sin reintentos (`OrderSagaRabbitTests.Un_mensaje_ilegible_...`).

## 4. Endpoints internos de stock (Procesamiento de pedidos → Inventario)

| Endpoint | Qué hace | Respuestas |
|---|---|---|
| `POST /internal/v1/stock/reservations`, cuerpo `{ orderId, items: [{ productId, quantity }] }` | Reserva el stock de todo el pedido o de nada. Idempotente por `orderId` | 200 reservado (también al repetir); 409 sin stock suficiente (no reserva nada); 400 datos inválidos |
| `POST /internal/v1/stock/reservations/{orderId}/confirm` | Pasa las reservas de `Reservada` a `Confirmada` después del cobro | 200 (también al repetir); 404 el pedido no tiene reserva; 409 su stock ya se liberó |
| `POST /internal/v1/stock/reservations/{orderId}/release?reason=` | Devuelve el stock. `reason`: `Liberacion` (por defecto, compensación de la SAGA) o `Cancelacion` (cancelación del admin) | 200 (también al repetir); 400 motivo desconocido |

- **Acceso:** los tres exigen el token del client `orders-worker`. Sin token responden 401; con el token de un usuario, aunque sea admin, 403.
- **Cliente:** `HttpStockClient` (módulo Pedidos). En el worker va envuelto en Polly (reintentos, timeout y circuit breaker). En la `api` (cancelación del admin y modo `Sync`) no reintenta, porque se llama a sí misma dentro de la request del usuario. Si Inventario no responde, la compra termina `Rechazado (StockNoDisponible)`. La cancelación llama a Inventario recién después de devolver el cobro y de guardar el pedido `Cancelado`: si no responde, el pedido queda `Cancelado` con el stock pendiente (`StockReleasePending`) y el barredor del worker (`PendingStockReleaseSweeper`) lo libera cuando Inventario vuelve. Si el que no responde es Pagos, el pedido sigue `Confirmado` y el admin repite la cancelación.
- **Tests:**
  - `HttpStockClientTests`: lo que manda el cliente y cómo interpreta cada respuesta.
  - `ApiTests`: los endpoints reales con su token, por ejemplo `Confirmar_la_reserva_responde_200_y_repetirla_tambien`.
  - `StockServiceTests` y `StockConcurrencyTests`: las reglas sobre PostgreSQL, con concurrencia.

## 5. API REST (`openapi-v1.json`)

- **De dónde sale:** se genera desde la API levantada (`/swagger/v1/swagger.json`) con `python tests/e2e/exportar_openapi.py`. Con `--check` no escribe nada y sale con error si el archivo y la API difieren. Última comprobación: 08/12/2026.
- **Qué controla `SwaggerTests`:**
  - El esquema de seguridad Bearer.
  - El candado y las respuestas 401 y 403, solo en los endpoints protegidos.
  - Que cada operación tenga resumen, etiqueta y respuesta de éxito.
  - El header `Idempotency-Key` de `POST /api/v1/orders`.
  - El esquema de las respuestas de los listados.
- **Errores:** todos con ProblemDetails (RFC 9457). Las validaciones devuelven un mensaje por campo.
- **Postman:** el mismo archivo se puede importar en Postman. La colección lista para usar está en [`postman/`](./postman/).

## 6. Versiones y cambios

| Contrato | Versión | Cambio compatible (no rompe al otro lado) | Cambio incompatible |
|---|---|---|---|
| gRPC | Paquete `payments.v1` | Agregar un campo con un número nuevo, o un rpc nuevo | Paquete nuevo, `payments.v2`, y los dos conviven hasta que el cliente se pasa |
| Mensaje | Implícita (v1) | Agregar un campo: quien lee ignora los que no conoce | Mensaje nuevo con otra routing key |
| REST | En la ruta: `/api/v1` y `/internal/v1`. Cada respuesta informa las versiones en el header `api-supported-versions` | Agregar un endpoint o un campo en una respuesta | `/api/v2`. Una versión que no existe responde 404 con ProblemDetails |

Los contratos y sus dos lados están en el mismo repositorio, así que un cambio se hace en un solo commit. Si un lado queda atrás, falla la compilación (gRPC) o los tests (mensaje y REST).
