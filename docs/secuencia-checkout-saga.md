# MercadoYa — Secuencia del checkout con SAGA y compensaciones

> **Estado:** implementado y verificado (SAGA orquestada por el `worker`, ver `OrderSagaProcessor` en `src/Modules/Pedidos/OrderSaga.cs`). Este documento describe el diseño y lo que hace el código.
> **Historial del documento:** la v3 agrega la confirmación de la reserva de stock tras el cobro (paso 5) y el historial de estados del pedido (5.2). La v2 agregó el escenario de falla de la reserva de stock (`StockNoDisponible`), el de falla al confirmar tras cobrar y las pruebas 9 y 10.
> **Documentos relacionados:** [`arquitectura-general.md`](./arquitectura-general.md) · [`consistencia-eventual.md`](./consistencia-eventual.md) · [`mensajeria.md`](./mensajeria.md) · [`pruebas-de-fallo.md`](./pruebas-de-fallo.md) · carpeta `contracts/`.

## 1. Qué resuelve este flujo

Comprar en MercadoYa involucra tres recursos que viven en lugares distintos: el **pedido** (módulo Pedidos), el **stock** (módulo Inventario) y el **cobro** (servicio `payments`, con su propia base de datos). No hay una transacción de base de datos que abarque los tres, así que la consistencia se logra con una **SAGA**: una secuencia de pasos locales, cada uno con una acción de **compensación** que deshace sus efectos si un paso posterior falla.

**Tipo de SAGA: orquestada.** El `worker` es el orquestador: conoce el orden de los pasos y decide qué compensar. Se eligió orquestación (y no coreografía por eventos) porque el flujo es corto y lineal, el estado queda centralizado y es más fácil de probar y de explicar en la defensa.

## 2. Participantes

| Participante | Rol en la SAGA |
|---|---|
| **Cliente (web)** | Inicia la compra y consulta el estado por polling |
| **api** | Crea el pedido Pendiente, publica el mensaje y expone el stock interno |
| **BD pedidos** | Guarda el pedido y su estado (esquema `pedidos`) |
| **RabbitMQ** | Entrega `OrderRequested` de forma durable |
| **worker** | Orquestador: ejecuta pasos y compensaciones |
| **payments** | Cobro simulado idempotente por gRPC |

## 3. Pasos, compensaciones e idempotencia

| Paso | Acción | Compensación | Idempotencia |
|---|---|---|---|
| 1 | Validar los datos de entrega y contacto (400 si faltan o son inválidos), crear el pedido en estado Pendiente y publicar `OrderRequested` | Marcar el pedido Rechazado | Header `Idempotency-Key` (índice único por usuario y clave) |
| 2 | Reservar stock (todos los ítems en una sola transacción) | Liberar la reserva | `StockReservation` única por `orderId` y producto: repetir devuelve 200 sin descontar de nuevo |
| 3 | Cobrar por gRPC (**punto de no retorno**) | Ninguna si el cobro se rechazó. Si el resultado del cobro se perdió (`PagoNoDisponible`) o el pedido se rechazó mientras otro worker cobraba, se pide la devolución (`RefundOrder`): ver 5.3 | `PaymentRecord` único por `orderId`: repetir devuelve el mismo resultado |
| 4 | Confirmar el pedido | — | La actualización de estado solo aplica si el pedido sigue Pendiente |
| 5 | Confirmar la reserva de stock (`Reservada` → `Confirmada`: la venta se concretó) | — | Repetirla responde 200 sin cambiar nada |

Una vez que el pago está aprobado se pasa el *pivote* de la SAGA: a partir de ahí ya no se compensa hacia atrás, solo se reintenta hacia adelante hasta confirmar. Como el cobro es idempotente, reintentar es seguro.

**Por qué la reserva se confirma después del pedido y no antes.** Una reserva `Confirmada` ya no la devuelve la compensación de la SAGA (`Liberacion`): solo la cancelación del admin (`Cancelacion`). Si se confirmara antes de cerrar el pedido y otro worker lo venciera justo en ese momento, el pedido quedaría Rechazado con el stock vendido y sin nadie que lo devuelva. Confirmando después, solo el ganador de la carrera (el que dejó el pedido Confirmado) toca la reserva. Si la confirmación de la reserva falla (Inventario no responde), el mensaje vuelve a la cola: en la reentrega el worker ve el pedido ya Confirmado y repite únicamente ese paso. El pedido no se rechaza ni se compensa, porque el stock ya está descontado; lo único que falta es la marca.

### Vista general

![SAGA del checkout con compensaciones](./saga-checkout.svg)

El diagrama resume los pasos, qué falla en cada uno y qué se compensa. Los diagramas de secuencia siguientes muestran el detalle de los mensajes (es un SVG: `saga-checkout.svg`).

## 4. Diagrama de secuencia completo

Incluye el camino feliz y las compensaciones posibles dentro del worker (sin stock, `api` de stock no disponible, pago rechazado y `payments` no disponible). Al rechazar, el worker deja primero el pedido Rechazado y después compensa; el vencimiento a los 15 minutos tiene su propio flujo (5.1).

```mermaid
sequenceDiagram
    autonumber
    actor C as Cliente (web)
    participant API as api
    participant DB as BD pedidos
    participant MQ as RabbitMQ
    participant W as worker (orquestador)
    participant STK as api (stock interno)
    participant PAY as payments (gRPC)

    C->>API: POST /api/v1/orders (Idempotency-Key)
    API->>DB: crear pedido Pendiente y commit
    API->>MQ: publicar OrderRequested (publisher confirms)
    API-->>C: 202 Accepted (orderId)

    loop polling cada 1 s (hasta estado final o 30 s)
        C->>API: GET /api/v1/orders/orderId
        API-->>C: estado actual
    end

    MQ->>W: entregar OrderRequested (prefetch 10)
    W->>DB: leer pedido
    Note over W,DB: Si el pedido ya no esta Pendiente - ack y fin (mensaje duplicado)

    W->>STK: POST reservar stock (orderId, items) con token de servicio
    alt Sin stock suficiente
        STK-->>W: 409 Conflict
        W->>DB: pedido Rechazado (SinStock)
        W->>MQ: ack
        Note over W,PAY: No se cobra y no hay nada que compensar
    else api de stock no disponible (timeout o caida)
        W--xSTK: timeout y reintentos agotados
        W->>DB: pedido Rechazado (StockNoDisponible)
        Note over W,STK: COMPENSACION - se intenta liberar por si la reserva se aplico (idempotente). Si falla, el mensaje vuelve a la cola (6.3)
        W->>STK: POST liberar reserva (orderId)
        W->>MQ: ack
    else Stock reservado
        STK-->>W: 200 OK
        W->>PAY: ChargeOrder (orderId, amountCents) con deadline 5 s y Polly
        alt Pago aprobado
            PAY-->>W: Aprobado
            W->>DB: pedido Confirmado (y su fila en el historial)
            W->>STK: POST confirmar reserva (orderId)
            STK-->>W: 200 OK (Reservada pasa a Confirmada)
            W->>MQ: ack
        else Pago rechazado
            PAY-->>W: Rechazado (motivo)
            W->>DB: pedido Rechazado (PagoFallido)
            Note over W,STK: COMPENSACION - liberar stock (no hubo cobro)
            W->>STK: POST liberar reserva (orderId)
            STK-->>W: 200 OK
            W->>MQ: ack
        else Payments caido o lento
            W--xPAY: timeout y reintentos agotados o circuit breaker abierto
            W->>DB: pedido Rechazado (PagoNoDisponible)
            Note over W,PAY: COMPENSACION - primero el stock y despues la devolucion, por si el cobro se aplico aunque la respuesta no llego
            W->>STK: POST liberar reserva (orderId)
            STK-->>W: 200 OK
            W->>PAY: RefundOrder (orderId, amountCents)
            alt Payments responde
                PAY-->>W: Reembolsado, o nada cobrado
                W->>MQ: ack
            else Payments sigue sin responder
                W--xPAY: sin respuesta
                W->>MQ: reject con requeue (pausa de 10 s). En la reentrega se repite la compensacion; si se agotan las 6 entregas, orders.dead
            end
        end
    end

    C->>API: GET /api/v1/orders/orderId
    API-->>C: Confirmado o Rechazado (con motivo)
```

## 5. Estados del pedido

```mermaid
stateDiagram-v2
    [*] --> Pendiente: POST /orders
    Pendiente --> Confirmado: pago aprobado
    Pendiente --> Rechazado: SinStock / StockNoDisponible / PagoFallido / PagoNoDisponible / BrokerNoDisponible / Vencido
    Confirmado --> Entregado: admin
    Confirmado --> Cancelado: admin (devuelve el cobro y libera el stock)
    Rechazado --> [*]
    Entregado --> [*]
    Cancelado --> [*]
```

Cada cambio de estado queda en el historial del pedido (sección 5.2). La cancelación por parte del administrador no pasa por la SAGA: la `api` primero valida el motivo y escribe el cambio de estado **dentro de la transacción, sin confirmarla** (así los `CHECK` de la tabla ya se evaluaron), y recién después devuelve el cobro (`RefundOrder` por gRPC a `payments`, idempotente); a continuación confirma la transacción y, ya sin el bloqueo del pedido, libera el stock (también idempotente). Si la base rechaza el cambio, no se devolvió nada. Si falla la devolución del cobro (Pagos caído), la transacción se descarta: el pedido sigue Confirmado y la API responde 503 para que el administrador reintente; repetir es seguro porque la devolución es idempotente. Si la devolución se hizo, volver atrás no es posible, y dejar el pedido Confirmado permitiría entregarlo con el cobro devuelto: por eso el pedido se confirma como **Cancelado** (con la marca `StockReleasePending`, en la misma transacción que el estado y el historial) **antes** de llamar a Inventario, y recién después se libera el stock y se baja la marca. Si Inventario falla, el pedido queda Cancelado con la marca y lo termina el barredor del worker (sección 5.4). Se devuelve primero la plata para que, si algo falla a mitad de camino, lo peor que quede sea stock retenido de más y no stock a la venta de un pedido todavía confirmado.

**Dos administradores sobre el mismo pedido.** El cambio de estado se hace con la fila del pedido bloqueada (`SELECT ... FOR UPDATE` dentro de una transacción que abarca el guardado, la devolución y la liberación del stock). Si dos personas cancelan, o una entrega y otra cancela, a la vez, la segunda espera a que termine la primera, ya ve el estado nuevo y recibe **409**: el cobro se devuelve una sola vez y el historial queda con una sola fila del admin. Sin el bloqueo, ambas leían `Confirmado`, ambas llamaban a Pagos y a Inventario, y el pedido podía quedar `Entregado` con su cobro devuelto y su stock liberado. Si la espera supera los 30 s, responde 409 «Pedido en uso» y no se toca nada. El bloqueo solo lo toman los cambios del admin sobre pedidos Confirmados; la SAGA actualiza pedidos Pendientes, así que nunca se esperan entre sí. Costo aceptado: la transacción queda abierta durante las llamadas a Pagos e Inventario (unos segundos, hasta unos 20 s con las esperas y reintentos de Polly), lo cual es razonable para una acción manual del panel y poco frecuente.

**Cancelar exige un motivo.** El admin escribe por qué cancela (3 a 200 caracteres, contados como caracteres y no como unidades UTF-16, igual que PostgreSQL: un emoji cuenta 1; el panel lo pide en un formulario y la API responde 400 sin él). Si se manda un motivo al entregar, también debe tener de 3 a 200 caracteres. Queda en el historial junto con el nombre y el `sub` de Keycloak de quien lo hizo, y la tabla lo exige con un `CHECK`: no se puede cancelar un pedido sin decir por qué.

**Por qué el admin no puede cancelar un pedido Pendiente.** Es una decisión de diseño, no un olvido. Un pedido Pendiente está en manos de la SAGA y lo resuelve solo en segundos (o lo vence a los 15 minutos, sección 5.1). Si el admin lo cancelara a mano mientras el worker lo procesa, habría dos escritores sobre el mismo pedido: el worker podría reservar y cobrar un pedido ya cancelado, y habría que resolver esa carrera con compensaciones extra. Con la regla actual (solo se cancela lo Confirmado) cada estado tiene un único dueño: la SAGA decide hasta Confirmado o Rechazado, y el admin decide después.

### Datos de entrega y contacto

Todo pedido guarda cómo se entrega y cómo contactar al cliente: `DeliveryMethod` (`Retiro` en el local o `Envio` a domicilio), `DeliveryAddress` (obligatoria solo con `Envio`), `ContactPhone` (8 a 15 dígitos) y `ContactEmail`. La API los valida **antes** de reservar stock o cobrar (si faltan o son inválidos responde 400 y no se toca nada), la tabla `pedidos."Order"` los vuelve a exigir con restricciones `CHECK` (una fila inválida no entra ni por SQL directo) y la web aplica las mismas reglas en el paso 2 del checkout. Los datos forman parte de lo que identifica una compra repetida: la misma `Idempotency-Key` con otro carrito **o con otros datos de entrega** responde 409. El pedido los conserva aunque quede Rechazado, y el administrador los ve en el detalle del pedido para poder entregarlo o avisar al cliente.

### 5.1 Pedidos que se quedan Pendiente

Un pedido solo debería estar Pendiente unos segundos. Si no se resuelve, hay dos mecanismos (plazos en `PendingOrderPolicy`, configurables con `Orders__*` en el compose):

| Plazo | Qué pasa | Quién |
|---|---|---|
| 2 min sin novedades | Se vuelve a publicar `OrderRequested` (y de nuevo cada 2 min mientras siga Pendiente) | El **barredor** (`PendingOrderSweeper`) del worker, cada 60 s |
| 15 min desde que se creó | El pedido pasa a **Rechazado (`Vencido`)**: se devuelve el cobro si lo hubo (`RefundOrder`) y se libera el stock | La **SAGA**, cuando le llega el mensaje |

**Por qué hace falta el barredor.** La `api` guarda el pedido en PostgreSQL y después lo publica en RabbitMQ: son dos operaciones y no hay una transacción que las abarque. Si el proceso muere entre una y otra, el pedido queda Pendiente sin mensaje. El barredor lo detecta por la columna `PublishedAt` (la última vez que se publicó) y lo vuelve a publicar. Es seguro porque la SAGA es idempotente: un mensaje de más para un pedido ya resuelto se ignora. Con las dos réplicas del worker el reclamo de pedidos es atómico (`FOR UPDATE SKIP LOCKED`): cada pedido lo republica una sola.

**Por qué no un Outbox.** El patrón *Outbox* (guardar el mensaje en la misma transacción que el pedido y publicarlo después) da la misma garantía, pero agrega una tabla, un publicador y su propio reintento. El barredor logra el mismo resultado (el pedido nunca queda sin procesar) con una columna y un servicio chico, y reutiliza la idempotencia que la SAGA ya tiene. El costo es una demora de hasta unos 3 minutos en ese caso raro, que se acepta.

**Por qué vence a los 15 minutos.** Un pedido que no se pudo procesar en ese tiempo ya no es útil para el cliente, y mientras tanto retiene la clave de idempotencia y, si llegó a reservar, también el stock. Al vencer se devuelve el cobro (si lo hubo) y se libera el stock. La clave de idempotencia queda con ese pedido: repetir el `POST` con la misma clave devuelve el pedido Rechazado, no uno nuevo (la web usa una clave nueva en cada compra, así que el cliente puede volver a comprar).

**Qué pasa si vence mientras un worker lo está procesando.** El estado cambia con un `UPDATE ... WHERE Status = 'Pendiente'`, así que gana uno solo. Si gana el vencimiento, el worker que perdió libera el stock que haya reservado (si no, la reserva quedaría colgada de un pedido rechazado) y, si ya había cobrado, **devuelve ese cobro**. Si el cobro todavía no se había hecho, `payments` lo rechaza porque ya dejó el pedido `Anulado` o `Reembolsado` ([grpc-pagos.md](grpc-pagos.md#32-devolución-refundorder)). Si gana la confirmación, el vencimiento no hace nada.

**En modo `Sync` (sin worker) no hay barredor ni vencimiento.** Con `CHECKOUT_MODE=Sync` la `api` hace todo en la misma request y no hay mensaje ni SAGA: si el proceso muere a mitad de una compra, el pedido queda Pendiente y nadie lo republica ni lo vence. Es un costo aceptado del modo de respaldo, pensado para demostrar y depurar.

**Si falla la compensación del vencimiento** (por ejemplo `payments` no responde), el mensaje vuelve a la cola: en la reentrega la SAGA ve el pedido `Rechazado (Vencido)` y repite la devolución y la liberación, que son idempotentes. Si se agotan las entregas, el mensaje queda en `orders.dead` a la vista.

### 5.2 Historial de estados

Cada cambio de estado del pedido, el alta incluida, deja una fila en la tabla `pedidos."OrderStatusHistory"`: de qué estado a cuál, el motivo si fue un rechazo, **quién** lo hizo y **cuándo**. El admin lo ve en el detalle de cada pedido (`GET /api/v1/admin/orders/{id}/history`).

| Cambio | Quién figura | Cómo se escribe |
|---|---|---|
| Alta del pedido (sin estado anterior → Pendiente) | **Cliente**, con el nombre y el `sub` de su token | Con el pedido, en la misma transacción |
| Pendiente → Confirmado o Rechazado en la SAGA (incluye `Vencido`) | **Sistema**: `SAGA (worker)` | En la **misma sentencia SQL** que cambia el estado (`WITH changed AS (UPDATE ... RETURNING) INSERT ... SELECT FROM changed`) |
| Pendiente → Confirmado o Rechazado en el checkout sincrónico de la API, o rechazo por RabbitMQ caído | **Sistema**: `Checkout (API)` | Con el pedido, en la misma transacción |
| Confirmado → Entregado o Cancelado | **Admin**, con el nombre y el `sub` de su token; si cancela, también el **motivo** | Con el pedido, en la misma transacción, con la fila del pedido bloqueada (sección 5) |

Además del nombre (que se muestra) se guarda el `sub` de Keycloak (`ActorId`), que no cambia aunque la persona cambie de nombre; el sistema no tiene id. Una tabla `CHECK` exige que las personas lleven id y el sistema no. El motivo de la cancelación va en la columna `Note`.

**Por qué en la misma sentencia.** El estado cambia con un `UPDATE ... WHERE Status = 'Pendiente'` para que, entre dos workers, gane uno solo. El `INSERT` del historial toma las filas que devolvió ese `UPDATE`: quien pierde la carrera no cambia nada y tampoco escribe nada, y quien gana no puede cambiar el estado sin dejar su fila ni al revés. Así el estado y su historial no quedan desparejos, ni siquiera si el proceso muere a mitad de camino.

**Qué no es.** Las republicaciones del barredor no son un cambio de estado y no figuran. Tampoco figuran los cambios de la reserva de stock (eso está en `StockReservation` y `StockMovement`). Es un registro de solo agregado: nada lo modifica y se borra junto con el pedido. Las filas se leen por el orden en que se escribieron (`Id`), no por la hora, para no depender de que los relojes coincidan.

### 5.3 Devolución del cobro al rechazar

El rechazo de un pedido solo deshace algo si ocurrió después de reservar el stock. Lo que se deshace depende del motivo:

| Motivo | Qué se compensa | Orden |
|---|---|---|
| `SinStock`, `BrokerNoDisponible` | Nada: no se reservó ni cobró | — |
| `StockNoDisponible`, `PagoFallido` | Se libera el stock; no hubo cobro | — |
| `PagoNoDisponible` | Se libera el stock y se pide la devolución, por si el cobro se aplicó aunque la respuesta no llegó | Primero el stock (no depende de Pagos, así no queda retenido mientras Pagos está caído) y después la devolución |
| `Vencido` | Se devuelve el cobro y se libera el stock | Primero la plata, como en la cancelación del admin |

Además, si un worker cobra un pedido que otro ya había rechazado (carrera con el vencimiento), este worker libera su reserva y devuelve su cobro. Que no haya nada cobrado (`NothingCharged`) cuenta como hecho. Si `payments` no responde, el mensaje vuelve a la cola y en la reentrega se repiten los pasos (todos idempotentes). Si Pagos sigue caído durante las 6 entregas (la primera y 5 reentregas, unos 50 s con la pausa de 10 s), el mensaje termina en `orders.dead` a la vista: el pedido figura Rechazado y queda por confirmar que no hay un cobro sin devolver. Se resuelve volviendo a publicar el mensaje ([pruebas-de-fallo.md](pruebas-de-fallo.md#4-cómo-leer-ordersdead)).

### 5.4 Cancelación con el stock pendiente de liberar

La cancelación del admin hace dos llamadas que no se pueden deshacer: una a Pagos (devolver el cobro) y otra a Inventario (liberar el stock). Si la **primera** falla no se tocó nada y el pedido sigue Confirmado. Una vez devuelto el cobro, dejar el pedido Confirmado permitiría marcarlo Entregado con la plata devuelta, así que el orden es: se devuelve el cobro, se confirma el pedido como Cancelado con la marca `StockReleasePending` (columna de `pedidos."Order"`, verdadera solo en un pedido Cancelado, guardada en la misma transacción que el estado y el historial), se suelta el bloqueo del pedido y **recién entonces** se libera el stock y se baja la marca. Si Inventario falla, o el proceso cae después del commit, la marca queda y el trabajo lo termina el worker.

El `PendingStockReleaseSweeper` del worker, cada 60 s, busca esos pedidos (`WHERE "StockReleasePending"`, con un índice parcial casi siempre vacío), le pide a Inventario que libere el stock (`POST /internal/v1/stock/reservations/{orderId}/release?reason=Cancelacion`, idempotente: repetirlo no devuelve el stock dos veces) y baja la marca. Si Inventario sigue caído, la marca queda y se reintenta en la pasada siguiente; después de tres fallos seguidos corta la pasada para no insistir. Con dos réplicas del worker, lo peor que pasa es que las dos pidan lo mismo: el stock vuelve una sola vez.

```mermaid
sequenceDiagram
    participant A as Admin (panel)
    participant API as api
    participant P as payments
    participant I as Inventario
    participant W as worker (barredor)
    A->>API: PATCH /admin/orders/{id}/status (Cancelado)
    API->>P: RefundOrder (idempotente)
    P-->>API: Reembolsado
    API->>API: COMMIT: Cancelado + StockReleasePending
    API-xI: liberar stock (falla)
    API-->>A: 200, pedido Cancelado
    loop cada 60 s mientras siga la marca
        W->>I: liberar stock (Cancelacion)
        I-->>W: 200 (cuando vuelve)
        W->>W: baja StockReleasePending
    end
```

## 6. Fallos de infraestructura

### 6.1 RabbitMQ caído al crear el pedido

```mermaid
sequenceDiagram
    autonumber
    actor C as Cliente (web)
    participant API as api
    participant DB as BD pedidos
    participant MQ as RabbitMQ

    C->>API: POST /api/v1/orders
    API->>DB: crear pedido Pendiente y commit
    API--xMQ: publicar OrderRequested (falla)
    API->>DB: pedido Rechazado (BrokerNoDisponible)
    API-->>C: 503 Service Unavailable
```

No queda un pedido huérfano: se marca Rechazado y el cliente recibe un error claro para reintentar.

### 6.2 El worker cae a mitad del procesamiento (reentrega)

```mermaid
sequenceDiagram
    autonumber
    participant MQ as RabbitMQ
    participant W1 as worker 1
    participant W2 as worker 2
    participant DB as BD pedidos
    participant STK as api (stock interno)
    participant PAY as payments (gRPC)

    MQ->>W1: entregar OrderRequested
    W1->>STK: reservar stock (orderId)
    STK-->>W1: 200 OK
    Note over W1: El worker cae antes de enviar el ack
    MQ->>W2: reentregar OrderRequested (sin ack previo)
    W2->>DB: leer pedido (sigue Pendiente)
    W2->>STK: reservar stock (orderId)
    STK-->>W2: 200 OK (ya estaba reservado, no descuenta de nuevo)
    W2->>PAY: ChargeOrder (orderId)
    PAY-->>W2: Aprobado (cobro unico por orderId)
    W2->>DB: pedido Confirmado
    W2->>MQ: ack
```

Si el mismo mensaje llegara de nuevo con el pedido ya Confirmado, el worker lo reconoce por el estado y no reserva ni cobra otra vez. Solo repite la confirmación de la reserva de stock, que es idempotente, por si la vez anterior falló; después envía el ack.

### 6.3 Falla de la propia compensación

Al rechazar un pedido, el worker **primero** lo deja Rechazado (con su motivo) y **después** compensa (libera el stock y, según el motivo, devuelve el cobro: sección 5.3). Si la compensación falla (por ejemplo, `api` no disponible momentáneamente), el worker **no confirma** el mensaje y lo devuelve a la cola. En la reentrega ve el pedido ya Rechazado y repite la compensación; como es idempotente, repetirla es seguro. Este orden evita que, si el worker cae entre ambos pasos, un pedido ya compensado se vuelva a reservar o cobrar. Tras agotar las entregas (`x-delivery-limit` 5: la primera y 5 reentregas, 6 en total) el mensaje va al DLX y a la cola `orders.dead` para intervención manual: el pedido figura Rechazado, pero puede quedar stock reservado y, si el cobro se aplicó, el cobro sin devolver (la cola muerta lo deja a la vista). Se resuelve volviendo a publicar el mensaje: el worker repite la compensación completa ([pruebas-de-fallo.md](pruebas-de-fallo.md#4-cómo-leer-ordersdead)). Liberar solo la reserva a mano no alcanza, porque no devuelve el cobro. Un mensaje ilegible o de un pedido inexistente va directo a `orders.dead`, sin reintentos.

## 7. Tabla resumen de escenarios

| Escenario | Qué ocurre | Compensación | Estado final |
|---|---|---|---|
| Camino feliz | Reserva y cobro correctos | — | **Confirmado** |
| Sin stock | La reserva responde 409 | Nada (no se reservó ni cobró) | **Rechazado** (SinStock) |
| `api` de stock caída o lenta | Timeout y reintentos agotados al reservar | Liberar (idempotente) por si la reserva se aplicó | **Rechazado** (StockNoDisponible) |
| Pago rechazado | `payments` devuelve Rechazado | Liberar stock | **Rechazado** (PagoFallido) |
| `payments` caído o lento | Timeout, reintentos y circuit breaker | Liberar stock y pedir la devolución por si el cobro se aplicó (5.3) | **Rechazado** (PagoNoDisponible) |
| RabbitMQ caído al crear | La publicación falla | Marcar el pedido Rechazado | **Rechazado** (BrokerNoDisponible), 503 al cliente |
| Worker o RabbitMQ caídos tras el 202 | Cola durable conserva el mensaje | — | **Pendiente**, luego se resuelve |
| La `api` cae entre guardar el pedido y publicarlo | El pedido existe pero no hay mensaje | El barredor del worker lo vuelve a publicar a los 2 min | **Pendiente** y luego **Confirmado** o **Rechazado** |
| Pedido Pendiente más de 15 min | El sistema no pudo procesarlo (por ejemplo, el worker estuvo caído todo ese tiempo) | Devolver el cobro si lo hubo y liberar el stock | **Rechazado** (Vencido) |
| Falla al confirmar tras cobrar | La actualización a Confirmado falla (BD no disponible) | Ninguna: se reintenta hacia adelante | **Pendiente** y luego **Confirmado**: el mensaje se reentrega y el cobro idempotente devuelve el mismo resultado |
| Falla al confirmar la reserva de stock | El pedido ya quedó Confirmado, pero Inventario no responde al confirmar la reserva | Ninguna: el pedido y el stock descontado están bien; se reintenta solo la marca `Confirmada` | **Confirmado**; el mensaje se reentrega y repite únicamente la confirmación de la reserva (la reserva sigue `Reservada` hasta entonces; si el admin cancela en el medio, igual se devuelve) |
| Mensaje duplicado | Idempotencia por estado, reserva y pago | — | Se procesa una sola vez |
| Un worker cobra un pedido que otro ya rechazó (carrera con el vencimiento) | El `UPDATE` a Confirmado no aplica | Liberar la reserva y devolver el cobro | **Rechazado** (Vencido), sin plata cobrada |
| Inventario no responde al cancelar, después de devolver el cobro | La liberación del stock falla cuando el cobro ya está devuelto | El pedido se cancela igual y queda marcado `StockReleasePending`; el barredor del worker libera el stock (motivo `Cancelacion`, idempotente) y baja la marca cuando Inventario responde | **Cancelado**; mientras tanto el stock queda retenido de más |
| Dos admins cambian el mismo pedido a la vez | La fila del pedido está bloqueada: el segundo espera | El segundo ve el estado nuevo y recibe 409; el cobro se devuelve una sola vez | **Cancelado** o **Entregado** (el que llegó primero) |
| Dos compras del último stock | Reserva atómica: una gana | Ninguna para la ganadora | Una **Confirmado**, la otra **Rechazado** (SinStock) |
| Falla la compensación | Reintentos y, luego, DLX | Volver a publicar el mensaje desde `orders.dead`: repite la devolución del cobro y la liberación del stock | **Rechazado**; mientras tanto puede quedar stock reservado y un cobro sin devolver (el mensaje en `orders.dead` lo deja a la vista) |

## 8. Resiliencia aplicada a las llamadas del worker

Implementada con Polly (`Resilience.cs`). Un mismo pipeline, compartido por todos los mensajes, protege cada dependencia: reintentos (afuera) → circuit breaker → timeout por intento (adentro).

| Parámetro | Valor |
|---|---|
| Timeout por intento | 5 s |
| Reintentos | 3, con backoff exponencial (base 0,5 s) y jitter |
| Circuit breaker | Se abre si fallan al menos la mitad de las llamadas de los últimos 30 s (mínimo 5 llamadas); permanece abierto 30 s y luego prueba una llamada (semiabierto) |
| Qué se reintenta | Caídas de red, timeouts, 5xx, 408 y 429. **No** se reintentan los 4xx, el "sin stock" (409) ni el pago rechazado: son respuestas válidas o errores que fallarían igual |
| Por qué es seguro reintentar | Reservar, liberar y cobrar son idempotentes por pedido |
| Circuito abierto | Falla enseguida, sin llamar al servicio caído y sin gastar los 5 s de timeout |
| Pago caído (reintentos agotados o circuito abierto) | `PagoNoDisponible`: se libera el stock y se rechaza el pedido |
| Stock caído | `StockNoDisponible`; si la liberación falla se reencola (pausa de 10 s) |
| Ack del mensaje | Manual, solo al llegar a un estado final del flujo |
| Consumo | `prefetch 10` y un mensaje a la vez dentro de cada réplica; 2 réplicas del worker como consumidores competidores (`deploy.replicas` en `docker-compose.yml`) |

Los cambios de estado del pedido son condicionales (`UPDATE ... WHERE Status = 'Pendiente'`), así que dos réplicas que reciban el mismo pedido no lo finalizan dos veces.

## 9. Consistencia

- **Stock:** consistente. La reserva usa una actualización atómica del tipo `UPDATE ... SET stock = stock - n WHERE stock >= n` dentro de una transacción, de modo que nunca se vende dos veces el mismo stock.
- **Resultado del pedido:** eventualmente consistente. Entre el `202 Accepted` (paso 4) y el estado final hay una ventana en la que el pedido figura Pendiente. La web la cubre con polling.
- **Prioridad ante particiones:** el diseño prefiere la **integridad del stock y la coherencia final del pedido** antes que dar una respuesta inmediata; por eso el checkout es asíncrono y ante fallos rechaza o espera en lugar de aceptar ventas sin respaldo.

## 10. Limitaciones conocidas y mejoras

| Limitación | Detalle | Mejora posible |
|---|---|---|
| Ventana entre commit y publicación | Si la `api` cae justo después de guardar el pedido y antes de publicar, el pedido queda sin mensaje hasta que el barredor lo republica (hasta ~3 min; ver 5.1). No es un Outbox: no hay garantía instantánea | Patrón **Outbox** si hiciera falta publicar al instante |
| Devolución del cobro | La cancelación del admin y el vencimiento llaman a `RefundOrder` ([grpc-pagos.md](grpc-pagos.md#32-devolución-refundorder)). Si `payments` no responde, el pedido no se cancela (503, el administrador reintenta) o el mensaje vuelve a la cola (vencimiento) | — |
| Stock pendiente de liberar tras una cancelación | Si Inventario no responde después de devolver el cobro, el pedido queda `Cancelado` y el stock retenido hasta la próxima pasada del barredor con Inventario arriba (cada 60 s). En modo `Sync` no hay worker: queda pendiente hasta que vuelve el modo normal | Si hiciera falta liberarlo sin worker, un endpoint del panel que ejecute la misma liberación |
| Reserva `Reservada` en un pedido Confirmado | Si Inventario falla al confirmar la reserva y se agotan las 6 entregas, el pedido queda Confirmado con la reserva `Reservada` en lugar de `Confirmada`. El stock está bien descontado y la cancelación del admin devuelve ambas; solo la marca no coincide | Revisar `orders.dead`: el mensaje queda a la vista |
| Cobro cuyo resultado se perdió | Si el cobro se aprobó pero `payments` no llegó a responder (timeout), el pedido se rechaza como `PagoNoDisponible` y se pide la devolución (5.3). Si Pagos sigue caído tras las 6 entregas, el mensaje va a `orders.dead` y hay que confirmar a mano que no quedó un cobro sin devolver | Reintentar la devolución con una espera más larga que la de la cola |
| Transacción abierta durante la cancelación | El bloqueo del pedido mantiene una transacción abierta mientras se llama a Pagos, hasta devolver el cobro; ya no mientras se llama a Inventario, porque se confirma antes. Si el proceso o la base caen entre la respuesta de Pagos y el commit (milisegundos), el pedido queda Confirmado con el cobro devuelto y el reintento lo repara | Aceptado para una acción manual de admin; para cerrar esa ventana del todo, un estado intermedio `Cancelando` que guarde la intención antes de devolver el cobro, con un barredor que la termine |
| Orquestador único lógico | Todo el conocimiento del flujo está en el worker | Aceptable por la simplicidad; es la contracara de elegir orquestación |

## 11. Pruebas de la SAGA

Escenarios para probar la SAGA. Para cada tipo de falla, cómo ejecutarlo a mano y qué test automático lo cubre: [pruebas-de-fallo.md](pruebas-de-fallo.md).

1. Compra exitosa de punta a punta.
2. Compra de un producto sin stock.
3. Pago rechazado: verificar que el stock vuelve a su valor original.
4. Detener `payments` durante una compra: verificar reintentos, circuit breaker, compensación y estado `PagoNoDisponible`.
5. Detener RabbitMQ y crear un pedido: verificar el 503 y el estado `BrokerNoDisponible`.
6. Detener el worker, crear pedidos y volver a levantarlo: verificar que se procesan.
7. Dos compras simultáneas del último stock: solo una se confirma.
8. Reenviar el mismo mensaje: verificar que no hay doble descuento ni doble cobro.
9. Detener `api` (o bloquear `/internal/v1/stock`) durante el procesamiento: verificar reintentos y estado `StockNoDisponible` sin stock descontado.
10. Provocar un fallo al confirmar el pedido tras el cobro: verificar que el mensaje se reentrega y termina Confirmado sin doble cobro.
11. Comprar y mirar la reserva (`SELECT "Status" FROM catalogo."StockReservation"`): queda `Confirmada`. Cancelar el pedido desde el panel: la reserva pasa a `Liberada` y el stock vuelve.
12. Abrir el detalle de un pedido en el panel de admin: el historial muestra el alta, el cambio de la SAGA y el del admin, cada uno con quién lo hizo y, si se canceló, el motivo.
13. Dos administradores cancelan (o uno entrega y otro cancela) el mismo pedido a la vez: gana uno, el otro recibe 409 y el cobro se devuelve una sola vez.
14. Repetir `POST /orders` con la misma `Idempotency-Key` y otro carrito (o otros datos de entrega): responde 409 y no crea ni devuelve ningún pedido.
15. `POST /orders` sin forma de entrega, teléfono o email (o con `Envio` y sin dirección): responde 400 y no se reserva ni cobra nada.
