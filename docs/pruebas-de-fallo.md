# Pruebas de fallo

Qué pasa cuando algo se cae o dos clientes compiten por lo mismo, cómo comprobarlo a mano y qué test automático lo cubre.
El comportamiento esperado de cada escenario está en [secuencia-checkout-saga.md](secuencia-checkout-saga.md) (§6, §7 y §8).

## 1. Qué está automatizado

| Escenario | Test | Qué demuestra |
|---|---|---|
| Doble compra del último stock | `LastStockSagaTests.Dos_compras_del_ultimo_stock_...` | Dos pedidos procesados a la vez por la SAGA real sobre PostgreSQL: uno Confirmado, otro Rechazado (SinStock), stock en 0 |
| Muchos compradores, poco stock | `LastStockSagaTests.Veinte_pedidos_sobre_cinco_unidades_...` | 20 pedidos sobre 5 unidades: exactamente 5 Confirmados y el stock nunca queda negativo |
| Pago rechazado | `LastStockSagaTests.El_pago_rechazado_devuelve_el_stock_reservado` | La compensación devuelve el stock y la reserva queda `Liberada` |
| Payments caído | `LastStockSagaTests.Con_Payments_caido_...` | Pedido Rechazado (PagoNoDisponible) y stock liberado |
| Mensaje duplicado | `LastStockSagaTests.El_mismo_mensaje_procesado_a_la_vez_...` y `..._reentregado_despues_de_confirmar_...` | El stock se descuenta una sola vez, aunque dos workers procesen el mismo pedido |
| Worker apagado | `OrderSagaRabbitTests.Un_pedido_publicado_con_el_worker_apagado_...` | La cola durable conserva el mensaje y se procesa al arrancar |
| Worker que cae a mitad de un pedido | `OrderSagaRabbitTests.Si_el_worker_se_apaga_a_mitad_...` | Sin ack, RabbitMQ devuelve el mensaje a la cola y otra réplica lo termina |
| Dos réplicas del worker | `OrderSagaRabbitTests.Dos_workers_reparten_...` | Consumidores competidores: cada pedido se procesa una sola vez |
| Mensaje ilegible | `OrderSagaRabbitTests.Un_mensaje_ilegible_...` | Va directo a `orders.dead`, sin reintentos |
| Compensación que nunca funciona | `OrderSagaRabbitTests.Si_la_compensacion_nunca_funciona_...` | Reintentos hasta `x-delivery-limit` y después `orders.dead` |
| RabbitMQ caído al crear el pedido | `OrderSagaRabbitTests.Con_RabbitMQ_caido_...` y `CheckoutAsyncTests` | El publisher falla enseguida (sin colgar la request); el checkout responde 503 y deja el pedido Rechazado (BrokerNoDisponible) |
| Reserva confirmada tras el cobro | `OrderSagaProcessorTests.Despues_de_confirmar_...`, `..._Inventario_no_responde_al_confirmar_...` y `LastStockSagaTests.Un_pedido_confirmado_deja_su_reserva_Confirmada_...` | La reserva pasa a `Confirmada` después de confirmar el pedido; si Inventario falla, el mensaje se reentrega y repite solo esa confirmación, sin reservar ni cobrar de nuevo |
| Historial de estados | `OrderHistoryStoreTests`, `OrderStateMachineTests`, `CheckoutServiceTests` | Cada cambio deja su fila con quién (nombre e id) y por qué (rechazo o motivo de la cancelación); dos workers de la SAGA a la vez sobre un pedido Pendiente dejan una sola fila (la del que gana el `UPDATE ... WHERE Status = 'Pendiente'`); las restricciones de la tabla rechazan filas incoherentes |
| Dos admins sobre el mismo pedido | `AdminOrderServiceTests.Entregar_y_cancelar_a_la_vez_...`, `..._Dos_cancelaciones_a_la_vez_...` y `OrderHistoryStoreTests.Dos_admins_a_la_vez_...` | Con la fila bloqueada, gana uno y el otro recibe 409; el cobro se devuelve y el stock se libera una sola vez y queda una sola fila del admin (el de `OrderHistoryStoreTests` corre sobre PostgreSQL real). Esto es lo que garantiza el bloqueo; la SAGA tiene su propio mecanismo (fila anterior) |
| Cancelar con motivo | `AdminOrderServiceTests` (motivo ausente, corto o largo), `OrderHistoryStoreTests` (`CHECK` de la tabla) | Cancelar sin motivo se rechaza en la API (400) y en la base; el motivo y el id del admin quedan en el historial |
| Devolución del cobro al rechazar | `OrderSagaProcessorTests.Pagos_caido_...` y `Si_pierde_la_carrera_despues_de_cobrar_...` | `PagoNoDisponible` libera el stock y pide la devolución; si un worker cobra un pedido ya rechazado, devuelve su cobro; si Pagos no responde se reintenta con el stock ya liberado |
| Misma clave con otro carrito | `CheckoutServiceTests.Misma_clave_con_otro_carrito_...` | Responde 409 sin crear ni devolver ningún pedido, también cuando la otra request gana la carrera |
| Stock o Payments lentos o caídos | `ResilienceTests`, `OrderSagaProcessorTests` | Reintentos, circuit breaker y mapeo a `StockNoDisponible` / `PagoNoDisponible` |

Los tests con `Category=Integracion` usan contenedores descartables (PostgreSQL y RabbitMQ con Testcontainers), así que necesitan Docker.
Para correr solo los que no lo necesitan: `dotnet test --filter "Category!=Integracion"`.

## 2. Pruebas manuales con todo el sistema levantado

Requisito: `docker compose up -d --build` con el sistema sano (`docker compose ps` muestra todo `healthy`).
Los pedidos se crean desde la web (`http://localhost:3000`, usuario `cliente@mercadoya.local` / `Cliente123!`); el stock y los estados se ven con el panel admin (`admin@mercadoya.local` / `Admin123!`) o con SQL:

```powershell
"SELECT left(""Id""::text,8) AS pedido, ""Status"", ""Reason"" FROM pedidos.""Order"" ORDER BY ""CreatedAt"" DESC LIMIT 5;" | docker compose exec -T postgres psql -U mercadoya -d mercadoya
```

RabbitMQ Management (`http://localhost:15672`, `mercadoya` / `mercadoya_dev`) muestra las colas `orders` y `orders.dead`.
Los logs de los workers: `docker compose logs -f worker`.

Después de cada prueba, dejar el sistema sano antes de la siguiente (`docker compose up -d`).

### 2.1 RabbitMQ caído

1. `docker compose stop rabbitmq`
2. En la web, confirmar un pedido.
3. **Esperado:** error claro ("No pudimos enviar el pedido a procesar"), la API responde `503`, el pedido figura `Rechazado / BrokerNoDisponible`, el stock no cambia y el catálogo se sigue viendo (la lectura no depende de RabbitMQ).
4. En los logs del worker aparece "No se pudo consumir la cola ... se reintenta en 5 s".
5. `docker compose start rabbitmq`
6. **Esperado:** el worker vuelve a conectarse solo ("consumiendo la cola orders") y un pedido nuevo se confirma, sin reiniciar nada.

### 2.2 Payments caído

1. `docker compose stop payments`
2. En la web, confirmar un pedido.
3. **Esperado:** el pedido queda `Pendiente` unos segundos (reintentos con espera creciente) y termina `Rechazado / PagoNoDisponible`; el stock vuelve a su valor original; la pantalla de seguimiento muestra el rechazo y el carrito recupera los productos.
4. Repetir con 5 o más pedidos seguidos: en los logs aparece el circuit breaker abierto (`BrokenCircuitException`; cuando pasan los 30 s el circuito pasa a semiabierto y prueba una llamada real) y los pedidos siguientes se rechazan al instante, sin esperar los timeouts.
5. `docker compose start payments`
6. **Esperado:** pasados unos 30 s (el breaker prueba de nuevo) los pedidos vuelven a confirmarse.

**Efecto de la devolución al rechazar.** Al rechazar por `PagoNoDisponible` la SAGA libera el stock y además pide la devolución del cobro (por si el cobro se aplicó y la respuesta no llegó), pero con `payments` apagado esa devolución también falla. Por eso, además del resultado de arriba, el mensaje se reentrega (cada ~10 s, sin frenar a los demás pedidos: la pausa corre aparte) y, si `payments` sigue caído tras las 5 entregas, termina en `orders.dead` (a la vista, sección 4). El pedido y el stock ya están bien; lo único pendiente es confirmar que no quedó un cobro sin devolver. Si `payments` vuelve antes de agotar las entregas, la devolución responde que no había nada cobrado y el mensaje se confirma.

### 2.3 Worker caído

1. `docker compose stop worker`
2. Crear 3 pedidos desde la web: quedan `Pendiente` y la pantalla de seguimiento avisa que sigue en proceso. En Management, la cola `orders` muestra 3 mensajes.
3. `docker compose up -d worker`
4. **Esperado:** los 3 pedidos pasan a `Confirmado` y la cola queda en 0.

### 2.4 Stock (API interna) caído

1. `docker compose stop worker` y crear un pedido desde la web: queda `Pendiente` en la cola `orders`.
2. `docker compose stop api` y después `docker compose up -d --no-deps worker` (sin `--no-deps` el worker no arranca, porque espera a que la API esté sana).
3. Mirar los logs del worker enseguida (el proceso completo dura unos 2 minutos: cada intento contra la API apagada espera su timeout de 5 s; repetir el comando a medida que avanza): `docker compose logs -f worker`, o para filtrar en PowerShell `docker compose logs --since 3m worker | Select-String "stock|circuit|rechazado|liberar"`.
4. **Esperado, en este orden:**
   - Reserva: `[stock] intento 1 fallido (TimeoutRejectedException); se reintenta en ... ms`, luego el intento 2 y el 3, con una espera que crece (~0,5 s, ~1 s y ~2 s más el jitter). Con la API apagada el error suele ser el timeout de 5 s de cada intento (por eso salen espaciados unos 5 s) y el último puede ser `HttpRequestException: Name or service not known`, porque Docker deja de resolver el nombre `api`.
   - Se agotan los reintentos: `Fallo la reserva de stock del pedido ...` y `Pedido ... rechazado: StockNoDisponible`.
   - Compensación: la liberación también falla y el circuit breaker se abre al quinto fallo seguido (cuatro de la reserva y uno de la liberación): `[stock] circuit breaker ABIERTO por 30 s`. Después `No se pudo liberar el stock del pedido ...; se reintenta`.
   - El mensaje vuelve a la cola: el worker lo devuelve a los 10 s (sin dejar de procesar otros pedidos mientras tanto); cada reentrega falla enseguida (`BrokenCircuitException`; cuando pasan los 30 s el circuito pasa a semiabierto y prueba una llamada real) mientras el circuito sigue abierto. En Management se ve el contador de reentregas de `orders`.
5. **Resultado final:** el pedido queda `Rechazado / StockNoDisponible` (aunque la API vuelva, la reserva ya falló y no se confirma) y el stock no cambia. Si la API vuelve antes de agotar las reentregas (`docker compose start api`, dentro de ~2 minutos) la liberación funciona, el mensaje se confirma y `orders.dead` queda en 0. Si no vuelve, el mensaje termina en `orders.dead` (ver la sección 4: no hay nada reservado que devolver, se descarta).
6. Dejar el sistema sano: `docker compose up -d`.

### 2.5 Doble compra del último stock

1. En el panel admin dejar un producto con **stock 1**.
2. Abrir dos sesiones del navegador (una normal y otra privada) con el mismo producto en el carrito y confirmar los dos pedidos casi a la vez.
3. **Esperado:** un pedido `Confirmado` y el otro `Rechazado / SinStock`; el stock del producto queda en 0 (nunca negativo).

### 2.6 Dos réplicas del worker

1. `docker compose ps worker` muestra dos contenedores.
2. En Management, en la pestaña *Consumers* de la cola `orders` aparecen dos consumidores (`mercadoya-worker-<id>`).
3. Crear varios pedidos seguidos: los logs de ambos workers muestran pedidos distintos y ninguno se procesa dos veces.

### 2.7 Payments caído al cancelar un pedido

1. Comprar un producto desde la web y esperar a que el pedido quede `Confirmado`. Anotar el stock del producto.
2. `docker compose stop payments`
3. En el panel de administración, **Cancelar** ese pedido.
4. **Esperado:** aviso de que no se pudo devolver el cobro (503 "Pagos no disponible"); el pedido sigue `Confirmado` y el stock no cambia.
5. `docker compose start payments`, esperar unos 30 s (el breaker prueba de nuevo) y repetir **Cancelar**.
6. **Esperado:** el pedido pasa a `Cancelado` y el stock vuelve a su valor original. En la base `payments`, el registro del pedido figura `Reembolsado`. Cancelar de nuevo no devuelve nada dos veces (el pedido ya está `Cancelado`: 409).

### 2.8 Pedido sin mensaje (la API cae entre guardar y publicar)

Se simula perdiendo el mensaje: el pedido queda guardado pero la cola ya no lo tiene, y el barredor del worker tiene que volver a publicarlo. Los plazos salen de las variables `ORDERS_*` del compose; para no esperar 2 minutos se acortan. Las variables se definen en la **misma ventana de PowerShell** desde la que se corren los comandos de `docker compose` (compose las lee del entorno al crear el contenedor).

1. Sistema levantado y una sesión de cliente en la web (`http://localhost:3000`).
2. Acortar los plazos y recrear el worker (las dos réplicas toman los valores nuevos):
   ```powershell
   $env:ORDERS_SWEEP_INTERVAL_SECONDS = "5"
   $env:ORDERS_REPUBLISH_AFTER_SECONDS = "20"
   docker compose up -d worker
   ```
3. Apagar el worker: `docker compose stop worker`
4. En la web, comprar un producto: el pedido queda `Pendiente` ("Estamos procesando tu pedido"). En RabbitMQ Management (`http://localhost:15672`, `mercadoya` / `mercadoya_dev`), cola `orders`, hay 1 mensaje.
5. En esa misma pantalla, *Purge Messages* de la cola `orders`: el pedido sigue guardado como `Pendiente`, pero ya no hay mensaje.
6. Encender el worker: `docker compose start worker`
7. Mirar el log: `docker compose logs -f worker` (salir con Ctrl+C).
8. **Esperado:** en cuanto el worker arranca (el barredor revisa apenas inicia, y el pedido ya lleva más de 20 s sin publicarse) aparece `Pedido ... Pendiente desde ...: se volvio a publicar` y, un par de segundos después, `Pedido ... confirmado`. En la pantalla del pedido o en la lista del panel figura `Confirmado` (actualizar si hace falta).
9. Volver a los plazos normales: `Remove-Item Env:ORDERS_SWEEP_INTERVAL_SECONDS, Env:ORDERS_REPUBLISH_AFTER_SECONDS` y `docker compose up -d worker`.

### 2.9 Pedido que vence

Igual que la prueba anterior pero con el plazo de vencimiento corto (60 s en lugar de 15 min).

1. Acortar los plazos y recrear el worker:
   ```powershell
   $env:ORDERS_SWEEP_INTERVAL_SECONDS = "5"
   $env:ORDERS_REPUBLISH_AFTER_SECONDS = "20"
   $env:ORDERS_EXPIRE_AFTER_SECONDS = "60"
   docker compose up -d worker
   ```
2. Anotar el stock del producto que se va a comprar (en la web o en el panel de administración).
3. Apagar el worker: `docker compose stop worker`
4. Comprar ese producto desde la web: el pedido queda `Pendiente` y el mensaje espera en la cola `orders`.
5. Esperar más de 60 segundos y encender el worker: `docker compose start worker`
6. **Esperado:**
   - El pedido pasa a `Rechazado` con el motivo `Vencido` (en la tienda: "El pedido tardó demasiado en procesarse y venció…"; en el panel: "Venció sin procesarse"; el texto del panel dice 15 minutos aunque en la prueba el plazo sea de 60 s).
   - El log del worker dice `Pedido ... vencido`.
   - El stock del producto no cambió: el pedido nunca llegó a reservarlo.
   - En la base de pagos el pedido figura `Anulado` (se pidió la devolución antes de que existiera un cobro):
     ```powershell
     'SELECT "OrderId", "Status" FROM "PaymentRecord" ORDER BY "CreatedAt" DESC LIMIT 3;' | docker compose exec -T postgres psql -U mercadoya -d payments
     ```
7. Volver a los plazos normales: `Remove-Item Env:ORDERS_SWEEP_INTERVAL_SECONDS, Env:ORDERS_REPUBLISH_AFTER_SECONDS, Env:ORDERS_EXPIRE_AFTER_SECONDS` y `docker compose up -d worker`.

### 2.10 Compra confirmada: reserva e historial

No rompe nada: comprueba que la venta deja su marca en el stock y que el panel muestra quién hizo cada cambio.

1. Comprar un producto desde la web (usuario cliente).
2. Ver la reserva: debe figurar `Confirmada` (no `Reservada`).
   ```powershell
   'SELECT left("OrderId"::text,8) AS pedido, "ProductId", "Quantity", "Status" FROM catalogo."StockReservation" ORDER BY "CreatedAt" DESC LIMIT 3;' | docker compose exec -T postgres psql -U mercadoya -d mercadoya
   ```
3. En el panel de administración, abrir el pedido con **Ver detalle**: el historial muestra "Alta del pedido (Pendiente)" a nombre del cliente y "Pendiente → Confirmado" a nombre de `Sistema: SAGA (worker)`.
4. Cancelar el pedido desde el panel (el formulario pide el motivo; el botón no se habilita hasta escribir al menos 3 caracteres) y volver a abrir el detalle: aparece "Confirmado → Cancelado" a nombre de `Admin:` con tu nombre y el motivo que escribiste.
5. **Esperado:** la reserva pasó a `Liberada` (repetir la consulta del paso 2), el stock del producto volvió a su valor anterior y, en la base, el historial tiene tres filas del pedido:
   ```powershell
   'SELECT left("OrderId"::text,8) AS pedido, "FromStatus", "ToStatus", "Reason", "ActorType", "ActorName", "ActorId", "Note" FROM pedidos."OrderStatusHistory" ORDER BY "Id" DESC LIMIT 3;' | docker compose exec -T postgres psql -U mercadoya -d mercadoya
   ```

### 2.11 Dos admins sobre el mismo pedido

No rompe nada. Con dos pestañas no se logra la simultaneidad exacta (eso lo prueba el test sobre PostgreSQL), pero se ve lo que ve el segundo admin.

1. Comprar un producto y esperar a que el pedido quede `Confirmado`.
2. Abrir el panel de administración en dos pestañas del navegador, en **Pedidos**, con ese pedido visible en las dos.
3. En la pestaña A, **Cancelar** con un motivo y confirmar.
4. En la pestaña B (sin recargar), **Cancelar** con otro motivo y confirmar.
5. **Esperado:** la pestaña B muestra un aviso de transición no permitida (409: el pedido ya está `Cancelado`), recarga la lista y el pedido figura `Cancelado`. El cobro se devolvió una sola vez (en la base `payments`, un solo registro `Reembolsado`) y el historial tiene una sola fila de `Admin`, con el motivo de la pestaña A.

### 2.12 Misma clave de idempotencia con otro carrito

Dos formas, a elegir:

- **Con Postman** (carpeta **3. Cliente** de la colección, con el token del cliente): `Crear pedido` (**Esperado:** 202), `Repetir el mismo pedido (idempotencia)` (**Esperado:** 200 con el mismo `id`) y `Misma clave con otro carrito (409)` (**Esperado:** 409 «Clave de idempotencia reutilizada»).
- **Con el script** `python tests/e2e/prueba_idempotencia.py`: hace el mismo recorrido, cuenta los pedidos en la base antes y después de cada paso y sale con código 1 si algo no coincide.

En ambos casos, después del 409 no debe aparecer ningún pedido nuevo en `pedidos."Order"`:
```powershell
'SELECT left("Id"::text,8) AS pedido, "Status", "CreatedAt" FROM pedidos."Order" ORDER BY "CreatedAt" DESC LIMIT 4;' | docker compose exec -T postgres psql -U mercadoya -d mercadoya
```

## 3. Registro de resultados

Cada escenario se comprueba de dos maneras: el test automático (sección 1) y la prueba manual con el sistema completo (sección 2). La columna *Manual* se completa con fecha y resultado cada vez que se corre; la verificación desde cero del 25/11 (checklist E2E, [verificacion.md](verificacion.md)) cubrió los escenarios que figuran con esa fecha.

| Escenario | Test automático | Manual | Fecha | Observado |
|---|---|---|---|---|
| 2.1 RabbitMQ caído | `OrderSagaRabbitTests`, `CheckoutAsyncTests` | OK | 25/11 | E2E #12: 503 y pedido Rechazado (BrokerNoDisponible); #13: el catálogo responde y `/health/ready` sigue en 200; #14: al volver, una compra se confirma |
| 2.2 Payments caído | `LastStockSagaTests`, `ResilienceTests` | OK | 25/11 y 28/11 | 25/11 (E2E #11): Rechazado (PagoNoDisponible) y el stock vuelve. 28/11: con 5 o más pedidos seguidos, resultado según lo esperado (circuit breaker abierto, pedidos rechazados sin esperar los timeouts y recuperación al volver Payments) |
| 2.3 Worker caído | `OrderSagaRabbitTests` | OK | 28/11 | Resultado según lo esperado: con el worker apagado los pedidos quedan `Pendiente` en la cola `orders`; al levantarlo pasan a `Confirmado` y la cola vuelve a 0 |
| 2.4 Stock (API interna) caído | `ResilienceTests`, `OrderSagaProcessorTests` | OK | 28/11 | Con la API apagada: 3 reintentos del stock con espera creciente (timeouts de 5 s; el último falló por `Name or service not known`), pedido `Rechazado / StockNoDisponible` a los ~20 s, circuit breaker abierto y semiabierto en ciclos de 30 s, y la compensación reentregada cada ~10 s (`No se pudo liberar el stock ...; se reintenta`). Sin la API de vuelta, el mensaje terminó en `orders.dead` (2 mensajes: los dos pedidos `Rechazado / StockNoDisponible` de la prueba); el stock no cambió |
| 2.5 Doble compra del último stock | `LastStockSagaTests` | OK | 25/11 | E2E #10: una Confirmada y una Rechazada (SinStock); stock 0 |
| 2.6 Dos réplicas del worker | `OrderSagaRabbitTests.Dos_workers_reparten_...` | OK | 25/11 y 28/11 | 25/11: 2 consumidores en la cola `orders`. 28/11: con varios pedidos seguidos, resultado según lo esperado (los logs de ambas réplicas muestran pedidos distintos y ninguno se procesó dos veces) |
| 2.7 Payments caído al cancelar | `AdminOrderServiceTests` (devolución, `Unavailable` y reintento) | OK | 02/12 | Resultado según lo esperado: con `payments` apagado el pedido sigue `Confirmado` y el stock no cambia; al volver `payments`, cancelar lo pasa a `Cancelado` |
| 2.8 Pedido sin mensaje | `PendingOrderSweeperTests`, `OrderSagaStoreTests` (reclamo con `SKIP LOCKED`) | OK | 02/12 | Resultado según lo esperado: con la cola purgada, al encender el worker el barredor volvió a publicar el pedido (`se volvio a publicar`, ~2 s después de arrancar) y la SAGA lo confirmó 2 s más tarde. Lo republicó una sola réplica |
| 2.9 Pedido que vence | `OrderSagaProcessorTests` (vencimiento, compensación y carrera con otro worker) | OK | 02/12 | Resultado según lo esperado: el pedido quedó `Rechazado` por `Vencido`, el registro de Pagos quedó `Anulado` y el stock no cambió |
| 2.10 Reserva confirmada e historial | `OrderSagaProcessorTests`, `LastStockSagaTests`, `OrderHistoryStoreTests` | OK | 02/12 | Resultado según lo esperado: la reserva quedó `Confirmada` al comprar y `Liberada` al cancelar. El historial del pedido tuvo tres filas: el alta a nombre del cliente, `Pendiente → Confirmado` a nombre de `SAGA (worker)` y `Confirmado → Cancelado` a nombre del admin |
| 2.11 Dos admins sobre el mismo pedido | `AdminOrderServiceTests`, `OrderHistoryStoreTests.Dos_admins_a_la_vez_...` | OK | 03/12 | Resultado según lo esperado: con el pedido abierto en dos pestañas del panel, la segunda cancelación recibió el aviso de transición no permitida (409) y el pedido quedó `Cancelado` |
| 2.12 Misma clave con otro carrito | `CheckoutServiceTests.Misma_clave_con_otro_carrito_...` | OK | 03/12 | Con Postman: dos `Crear pedido` (202, dos pedidos), `Repetir el mismo pedido` con el mismo carrito (200, dos veces: no se duplicó) y con `quantity` 2 respondió **409** `Clave de idempotencia reutilizada` («Esa clave de idempotencia ya se usó para un pedido con otro contenido…»). En la base solo figuran los dos pedidos de los `Crear pedido`; ninguno posterior al 409 |

La devolución al rechazar por `PagoNoDisponible` (nota de 2.2) se agregó después de la última corrida de 2.2 y queda **pendiente de correr** (se completa en esta tabla con fecha y resultado cuando se haga).

Estado de la cola de errores al cerrar cada corrida: `orders.dead` debe estar en 0 (sección 4).

Para completar una fila pendiente: correr el escenario de la sección 2, anotar la fecha y escribir en *Observado* lo que se vio (estado final del pedido, stock, logs relevantes). Si el resultado no coincide con lo esperado, la fila se marca **Falla** y el hallazgo se agrega a [verificacion.md](verificacion.md) (sección *Hallazgos abiertos*).

## 4. Cómo leer `orders.dead`

La cola `orders.dead` debería estar siempre en 0. Si aparece un mensaje, es un caso que la SAGA no pudo resolver sola:

- JSON ilegible o pedido inexistente: se descarta tras revisar el contenido en Management (*Get messages*).
- Compensación que falló 5 veces: el pedido figura `Rechazado`, pero puede haber stock reservado sin devolver. Se corrige liberando la reserva con el endpoint interno de stock (`POST /internal/v1/stock/reservations/{orderId}/release`, requiere el token de servicio `orders-worker`) y se descarta el mensaje.
