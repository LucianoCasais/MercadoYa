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
| Dos admins sobre el mismo producto | `CatalogApiTests.Dos_admins_editan_el_mismo_producto_...`, `..._Cinco_ediciones_simultaneas_...`, `..._Guardar_un_formulario_abierto_antes_de_la_baja_...` y `..._Una_venta_y_un_ajuste_de_stock_mientras_se_edita_...` | El segundo admin recibe 409 y el cambio del primero queda; de cinco ediciones simultáneas con la misma versión se guarda una; guardar un formulario abierto antes de la baja no reactiva el producto; una venta o un ajuste de stock en el medio no dan 409 (todo sobre PostgreSQL real) |
| Cancelar mientras otros compran los mismos productos | `StockConcurrencyTests.Cancelar_y_comprar_a_la_vez_...` | 24 cancelaciones y 24 compras simultáneas de varios productos sobre PostgreSQL real: ninguna queda trabada esperando a otra (interbloqueo) y el stock cierra al detalle |
| Textos que la base rechazaría | `TextParityStoreTests`, `TextLimitsApiTests`, `TextRulesTests`, `AdminOrderServiceTests` | La API cuenta los textos en caracteres (como PostgreSQL) y rechaza NUL y controles: todo lo que acepta, la tabla lo guarda; un motivo de 2 emojis o de 2 caracteres responde 400, sin devolver el cobro ni tocar el pedido |
| Pausa de reencolado sin bloqueo | `OrderSagaRabbitTests.Un_mensaje_que_espera_para_volver_a_la_cola_no_frena_a_los_demas_pedidos` | Con la pausa en 20 s, el pedido de atrás se confirma en menos de 10 s |
| Módulo de pedidos sin catálogo | `PedidosModuleWiringTests` | El contenedor del worker (solo el módulo, con validación) se construye: no falta ninguna dependencia |
| Cancelar con motivo | `AdminOrderServiceTests` (motivo ausente, corto o largo), `OrderHistoryStoreTests` (`CHECK` de la tabla) | Cancelar sin motivo se rechaza en la API (400) y en la base; el motivo y el id del admin quedan en el historial |
| Cancelar con Inventario caído | `AdminOrderServiceTests.Si_falla_la_liberacion_despues_de_devolver_el_cobro_...`, `PendingStockReleaseSweeperTests` y `OrderStockReleasePendingTests` | Si Inventario falla después de devolver el cobro, el pedido queda `Cancelado` con la marca `StockReleasePending` (guardada con el historial, en PostgreSQL real) y no se puede entregar; el barredor libera el stock con el motivo `Cancelacion` cuando Inventario vuelve, y no lo hace dos veces |
| Devolución del cobro al rechazar | `OrderSagaProcessorTests.Pagos_caido_...` y `Si_pierde_la_carrera_despues_de_cobrar_...` | `PagoNoDisponible` libera el stock y pide la devolución; si un worker cobra un pedido ya rechazado, devuelve su cobro; si Pagos no responde se reintenta con el stock ya liberado |
| Misma clave con otro carrito | `CheckoutServiceTests.Misma_clave_con_otro_carrito_...` | Responde 409 sin crear ni devolver ningún pedido, también cuando la otra request gana la carrera |
| Stock o Payments lentos o caídos | `ResilienceTests`, `OrderSagaProcessorTests` | Reintentos, circuit breaker y mapeo a `StockNoDisponible` / `PagoNoDisponible` |

Los tests con `Category=Integracion` usan contenedores descartables (PostgreSQL y RabbitMQ con Testcontainers), así que necesitan Docker.
Para correr solo los que no lo necesitan: `dotnet test --filter "Category!=Integracion"`.

### 1.1 Los cuatro escenarios críticos

Son los escenarios que justifican la arquitectura (devolución de la segunda entrega, punto 3). Cada uno tiene tests de integración contra PostgreSQL o RabbitMQ reales, tests unitarios de la lógica y una comprobación con el sistema levantado. La última corrida completa (08/12/2026) dio 807 de 807 tests y 36 de 36 en el checklist E2E ([`verificacion.md`](./verificacion.md)).

| Escenario | Tests de integración (base o broker reales) | Tests unitarios | Con el sistema levantado |
|---|---|---|---|
| **Dos compras simultáneas de la última unidad** | `LastStockSagaTests.Dos_compras_del_ultimo_stock_una_queda_Confirmada_y_la_otra_Rechazada_por_SinStock` (la SAGA real sobre PostgreSQL); `LastStockSagaTests.Veinte_pedidos_sobre_cinco_unidades_confirman_exactamente_cinco`; `StockConcurrencyTests.Dos_compras_del_ultimo_stock_solo_una_gana` y `Veinte_compras_sobre_cinco_unidades_confirman_exactamente_cinco_y_nunca_hay_stock_negativo` | `OrderSagaProcessorTests.Sin_stock_rechaza_sin_cobrar_ni_liberar` | Checklist E2E, punto 10; prueba manual 2.5 |
| **Doble clic con la misma `Idempotency-Key`** | `StockConcurrencyTests.El_mismo_pedido_enviado_varias_veces_a_la_vez_descuenta_una_sola_vez`; `LastStockSagaTests.El_mismo_mensaje_procesado_a_la_vez_por_dos_workers_descuenta_el_stock_una_sola_vez`; `CheckoutApiTests.Doble_clic_con_varias_requests_a_la_vez_y_la_misma_clave_deja_un_solo_pedido_y_descuenta_el_stock_una_vez` (8 `POST /api/v1/orders` simultáneos contra PostgreSQL real). La base lo garantiza con `UNIQUE (UserId, IdempotencyKey)` | `CheckoutServiceTests.Reintento_con_la_misma_clave_devuelve_el_mismo_pedido_sin_reservar_otra_vez`, `..._en_otro_orden_es_el_mismo_pedido`, `Misma_clave_con_otro_carrito_en_una_carrera_tambien_es_409` y `Un_reintento_con_la_misma_clave_no_duplica_el_historial`; `CheckoutAsyncTests.Async_reintento_con_la_misma_clave_no_publica_otra_vez` | `python tests/e2e/prueba_idempotencia.py` (prueba manual 2.12) |
| **Pago rechazado con devolución de stock** | `LastStockSagaTests.El_pago_rechazado_devuelve_el_stock_reservado` y `Con_Payments_caido_el_pedido_se_rechaza_y_el_stock_se_libera` | `OrderSagaProcessorTests.Pago_rechazado_libera_el_stock_y_rechaza` y `Payments_caido_libera_el_stock_y_rechaza_por_pago_no_disponible` | Checklist E2E, puntos 5 ($ 9,99 → `PagoFallido`, el stock vuelve) y 11 (Payments caído) |
| **Broker caído** | `OrderSagaRabbitTests.Con_RabbitMQ_caido_el_publisher_falla_enseguida_y_no_queda_nada_publicado` (el publisher real contra un broker que no responde falla en menos de 15 s, y la cola real queda vacía); `Un_pedido_publicado_con_el_worker_apagado_se_conserva_y_se_confirma_al_arrancar` | `CheckoutAsyncTests.Async_con_RabbitMQ_caido_rechaza_el_pedido_con_BrokerNoDisponible`; `PendingOrderSweeperTests` (pedido guardado sin publicar) | Checklist E2E, puntos 12 a 14 (503 y `BrokerNoDisponible`, el catálogo sigue andando, y al volver se confirma una compra); pruebas manuales 2.1, 2.8 y 2.16 (comprar sin RabbitMQ) |

**Cómo se prueba el doble clic.** `CheckoutApiTests` manda 8 `POST /api/v1/orders` a la vez con la misma `Idempotency-Key` contra la API completa en memoria y PostgreSQL real (checkout en modo Sync). Comprueba que todas responden 200 con el mismo pedido, que queda una sola fila para la clave y que el stock se descontó una sola vez. El cobro se simula en memoria y el stock es el real (el cliente de stock del test entra por los endpoints internos de la misma API). La carrera con otro carrito (409) sigue probándose con un repositorio simulado, y `prueba_idempotencia.py` repite la request contra el sistema levantado, una después de otra.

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

**Efecto de la devolución al rechazar.** Al rechazar por `PagoNoDisponible` la SAGA libera el stock y además pide la devolución del cobro (por si el cobro se aplicó y la respuesta no llegó), pero con `payments` apagado esa devolución también falla. Por eso, además del resultado de arriba, el mensaje se reentrega (cada ~10 s, sin frenar a los demás pedidos: la pausa corre aparte) y, si `payments` sigue caído tras las 6 entregas (la primera y 5 reentregas), termina en `orders.dead` (a la vista, sección 4). El pedido y el stock ya están bien; lo único pendiente es confirmar que no quedó un cobro sin devolver. Si `payments` vuelve antes de agotar las entregas, la devolución responde que no había nada cobrado y el mensaje se confirma.

**Cómo comprobar la devolución al rechazar.** Dos corridas. Antes de empezar: `orders` y `orders.dead` en 0 en Management y el stock del producto anotado (panel admin → Productos).

*Corrida A: `payments` sigue caído.*

1. `docker compose stop payments` y comprar 1 unidad desde la web.
2. **Esperado:** el pedido termina `Rechazado / PagoNoDisponible` (consulta SQL del comienzo de la sección 2) y el stock vuelve al valor anotado.
3. Mirar los logs del worker: `docker compose logs --since 3m worker | Select-String "circuit|rechazado|devol|libera"`. **Esperado:** `Pedido ... rechazado: PagoNoDisponible` y después, varias veces, `Pagos no disponible para devolver el pedido ...` y `No se pudo devolver el cobro del pedido ...; se reintenta` (6 intentos en unos 70 s: el original y las 5 reentregas, alternando entre las dos réplicas), con el circuit breaker abriéndose y pasando a semiabierto.
4. A los 1 o 2 minutos, en Management: **esperado** `orders` en 0 y `orders.dead` con 1 mensaje. No queda ningún cobro sin devolver (con `payments` apagado nunca se cobró), así que se descarta: en `orders.dead`, *Purge Messages* (sección 4). Después, `docker compose start payments`.

*Corrida B: `payments` vuelve antes de agotar las entregas.*

1. `orders.dead` en 0. `docker compose stop payments` y comprar 1 unidad.
2. En cuanto el pedido figure `Rechazado` (unos segundos), `docker compose start payments`.
3. **Esperado:** esperar 2 minutos. El pedido sigue `Rechazado`, el stock volvió y **`orders` y `orders.dead` quedan en 0**: al volver `payments`, la devolución responde que no había nada cobrado y el mensaje se confirma. Si `payments` tarda más de ~50 s en volver, el mensaje puede terminar en `orders.dead` (el breaker queda abierto 30 s): repetir con menos demora.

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

1. En el panel admin dejar un producto con **stock 1** (con el ajuste de stock, sumando un número negativo hasta que el stock sea 1).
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

### 2.13 Reinicio automático de los contenedores

Todos los servicios tienen `restart: unless-stopped`: si el proceso de un contenedor muere, Docker lo levanta de nuevo. **`docker kill` y `docker compose stop` no sirven para simular una caída**: Docker los toma como una parada manual y el contenedor se queda detenido (el 04/12 se comprobó: la api matada con `docker kill` no volvió). La caída se simula terminando el proceso desde adentro del contenedor. Todos los comandos son de PowerShell, desde la raíz del repo; los nombres de los contenedores salen de `docker compose ps` (con el proyecto `mercadoya`: `mercadoya-api-1`, `mercadoya-worker-1`, etc.).

1. Comprobar que todo está sano: `docker compose ps` (los servicios en `Up`, y `healthy` los que tienen healthcheck).
2. Comprobar que la política quedó aplicada: `docker inspect -f "{{.HostConfig.RestartPolicy.Name}}" mercadoya-api-1`. **Esperado:** `unless-stopped`.
3. Simular la caída de la api terminando su proceso, esperar y mirar el estado:
   ```powershell
   docker exec mercadoya-api-1 sh -c "kill 1"
   Start-Sleep -Seconds 30
   docker compose ps
   docker inspect -f "{{.RestartCount}}" mercadoya-api-1
   ```
   **Esperado:** `mercadoya-api-1` vuelve solo a `Up (healthy)` (su columna `CREATED` no cambia: es el mismo contenedor reiniciado) y el contador de reinicios da `1`. Si los contenedores se recrearon antes con `docker compose up -d`, el contador parte de 0 desde ese momento.
4. Se puede repetir con otro servicio cambiando el nombre (por ejemplo `mercadoya-worker-1`); después, la web y una compra tienen que funcionar cuando todos estén `healthy`. PostgreSQL y RabbitMQ no pierden datos: sus volúmenes persisten.
5. **Antes, cerrar cualquier otro proyecto de Docker** (otro `docker compose` que arranque junto con Docker Desktop y use los mismos puertos: si ocupa uno de los nuestros, ese contenedor no puede arrancar). Después, cerrar Docker Desktop del todo (ícono de la ballena → *Quit Docker Desktop*; `docker ps` debe dar un error de conexión), volver a abrirlo y esperar a que el motor esté en marcha **sin correr ningún comando de Docker**. A los 1 o 2 minutos: `docker compose ps -a`. **Esperado:** los 8 contenedores en `Up` (y `healthy` los que tienen healthcheck), con `CREATED` anterior al reinicio y `Up About a minute` o similar; ninguno `Exited`. Los reinicios que hace Docker al arrancar **no** suman al `RestartCount`: se reconocen porque el `CREATED` no cambia pero el tiempo `Up` es de pocos minutos. (El 29/11, sin esta política, quedaban todos `Exited`.)
6. Contraprueba: `docker compose stop payments`. **Esperado:** `payments` queda detenido y no se reinicia (la parada manual se respeta; no aparece en `docker compose ps`). `docker compose start payments` lo vuelve a levantar.
7. Dejar el sistema sano: `docker compose up -d`.

Un servicio que falla al arrancar queda reiniciándose en bucle (`Restarting` en `docker compose ps`): la causa está en `docker compose logs <servicio>`.

### 2.14 Contraseña de RabbitMQ desde `.env`

La contraseña del usuario `mercadoya` sale solo de `RABBITMQ_PASSWORD` (el compose la escribe en las definiciones al arrancar el broker; ver [`revision-secretos.md`](./revision-secretos.md), H1). Para la prueba se define la variable en la sesión de PowerShell (así no se toca ningún archivo; con un `.env` en la raíz da lo mismo) y se borra al final. Todos los comandos son de PowerShell, desde la raíz del repo.

1. **Cambiar la contraseña y recrear RabbitMQ con su volumen vacío.** Se borra solo el volumen del broker (las colas se recrean desde `definitions.json`); la base de datos no se toca:
   ```powershell
   $env:RABBITMQ_PASSWORD = "Otra.Clave-2026"
   docker compose stop rabbitmq api worker
   docker compose rm -f rabbitmq
   docker volume rm mercadoya_rabbitdata
   docker compose up -d
   ```
2. **Comprobar la contraseña nueva:**
   ```powershell
   docker compose ps
   curl.exe -s -o NUL -w "%{http_code}`n" -u mercadoya:Otra.Clave-2026 http://localhost:15672/api/overview
   curl.exe -s -o NUL -w "%{http_code}`n" -u mercadoya:mercadoya_dev http://localhost:15672/api/overview
   ```
   **Esperado:** `rabbitmq`, `api` y `worker` en `healthy`; el primer `curl` da `200` y el segundo `401`. Después, en la web, comprar un producto: **Esperado:** el pedido queda `Confirmado` (api y worker usan la contraseña nueva).
3. **Contraseña inválida:**
   ```powershell
   $env:RABBITMQ_PASSWORD = "con espacio"
   docker compose up -d rabbitmq
   docker compose logs rabbitmq --tail 5
   ```
   **Esperado:** el contenedor no arranca y el log dice `RABBITMQ_PASSWORD esta vacia o tiene caracteres no permitidos (solo letras, numeros y . _ ~ + = @ % -)`. Se repite varias veces porque la política de reinicio lo vuelve a intentar.
4. **Volver al valor por defecto** (no dejar el sistema con la contraseña inválida):
   ```powershell
   Remove-Item Env:RABBITMQ_PASSWORD
   docker compose rm -sf rabbitmq
   docker volume rm mercadoya_rabbitdata
   docker compose up -d
   curl.exe -s -o NUL -w "%{http_code}`n" -u mercadoya:mercadoya_dev http://localhost:15672/api/overview
   ```
   **Esperado:** `200`, y los servicios `healthy`.

### 2.15 Textos con emojis (los largos se cuentan en caracteres)

PostgreSQL cuenta caracteres y JavaScript cuenta unidades UTF-16 (un emoji vale 2). La API y el formulario cuentan como la base: un emoji es 1. Necesita `docker compose up -d --build` si se actualizó la web. Los emojis se pueden pegar desde el teclado de emojis de Windows (`Win` + `.`).

1. Comprar un producto y esperar a que el pedido quede `Confirmado`. En el panel de administración, **Cancelar** ese pedido y escribir como motivo `🙂🙂` (dos emojis).
2. **Esperado:** el contador dice `2/200 (mínimo 3)` y el botón **Confirmar cancelación** sigue deshabilitado. Agregar un tercer `🙂`: el contador dice `3/200` y el botón se habilita. Volver sin confirmar (el pedido sigue `Confirmado`).
3. En el checkout, elegir **Envío a domicilio** y escribir como dirección `🏠🏠🏠` (3 emojis; el mínimo es 5). **Esperado:** el formulario marca la dirección como inválida y no deja avanzar. Con `🏠🏠🏠🏠🏠` (5) la acepta.
4. Para ver que la API también lo rechaza sin el formulario (la respuesta tiene que ser un 400 y no un 500, y el pedido tiene que seguir `Confirmado`): lo comprueban `TextLimitsApiTests` y `TextParityStoreTests` en `dotnet test`.

### 2.16 Modo de respaldo `Sync`: comprar sin RabbitMQ ni worker

Es la respuesta al riesgo de que la infraestructura agregada impida demostrar el sistema (devolución de la segunda entrega, punto 3). Con `CHECKOUT_MODE=Sync` la `api` hace los pasos de la SAGA dentro de la request, sin usar RabbitMQ ni el worker: reserva, cobra por gRPC y confirma, o compensa. Todos los comandos son de PowerShell, desde la raíz del repo.

1. Dejar a RabbitMQ sin poder arrancar, con la contraseña inválida de 2.14, y apagar los workers:
   ```powershell
   $env:RABBITMQ_PASSWORD = "con espacio"
   docker compose stop worker
   ```
2. Levantar lo demás en modo `Sync`:
   ```powershell
   $env:CHECKOUT_MODE = "Sync"
   docker compose up -d payments web
   docker compose ps
   docker compose exec api printenv Checkout__Mode
   ```
   **Esperado:** `up` avisa `optional dependency "rabbitmq" failed to start` y termina bien. A los pocos segundos, `postgres`, `keycloak`, `payments` y `api` en `healthy` y `web` en `Up`; `rabbitmq` en `Restarting`, `worker` no aparece, y el último comando responde `Sync`.
3. En la web, comprar un producto. **Esperado:** la confirmación trae el pedido ya `Confirmado`, sin pasar por la espera de `Pendiente`; el stock baja, la reserva queda `Confirmada` y el cobro, `Aprobado`.
4. Comprar una unidad de un producto de $ 9,99. **Esperado:** `Rechazado (PagoFallido)` y el stock vuelve.
5. En el panel, cancelar el pedido del paso 3 con un motivo. **Esperado:** `Cancelado`, el cobro queda `Reembolsado` y el stock vuelve. En el historial, el paso a `Confirmado` figura a nombre de `Checkout (API)` en lugar de `SAGA (worker)`.
6. Volver al modo normal:
   ```powershell
   Remove-Item Env:CHECKOUT_MODE, Env:RABBITMQ_PASSWORD
   docker compose up -d
   ```
   **Esperado:** los 8 contenedores levantados, `docker compose exec api printenv Checkout__Mode` responde `Async` y una compra se confirma por el worker.

**Por qué la `api` arranca sin RabbitMQ.** En el compose espera a que esté `healthy`, pero la dependencia es opcional (`required: false`, Docker Compose 2.20 o posterior): si RabbitMQ no arranca, la `api` y la `web` levantan igual. Para el `worker` es obligatoria, porque sin la cola no tiene nada que hacer. Por eso el paso 2 nombra los servicios: `docker compose up -d` a secas también levanta la `api` y la `web`, pero intenta arrancar el `worker` y termina con `dependency failed to start`.

### 2.17 Inventario no responde al cancelar, después de devolver el cobro

Inventario es la propia `api`, así que no se lo puede apagar sin apagar todo. Para que no responda solo en ese momento se retiene la fila del producto en la base durante 45 segundos: la liberación del stock espera ese bloqueo y la API corta a los 5 s (el mismo timeout que ante una caída). Comandos de PowerShell, desde la raíz del repo. Como ejemplo se usa el producto *Arroz largo fino 1 kg*; sirve cualquier otro, cambiando el nombre en las consultas.

1. Comprar 1 unidad del producto desde la web y esperar a que el pedido quede `Confirmado`. Anotar el stock:
   ```powershell
   'SELECT "Name", "Stock" FROM catalogo."Product" WHERE "Name" ILIKE ''%arroz largo fino%'';' | docker compose exec -T postgres psql -U mercadoya -d mercadoya
   ```
2. En una terminal, retener el producto durante 45 segundos (termina solo):
   ```powershell
   'BEGIN; SELECT "Id" FROM catalogo."Product" WHERE "Name" ILIKE ''%arroz largo fino%'' FOR UPDATE; SELECT pg_sleep(45); COMMIT;' | docker compose exec -T postgres psql -U mercadoya -d mercadoya
   ```
3. Mientras corre, en el panel de administración, **Cancelar** el pedido con un motivo (tarda unos 5 s). En otra terminal:
   ```powershell
   'SELECT left("Id"::text,8) AS pedido, "Status", "StockReleasePending" FROM pedidos."Order" ORDER BY "CreatedAt" DESC LIMIT 3;' | docker compose exec -T postgres psql -U mercadoya -d mercadoya
   ```
   **Esperado:** el panel muestra el pedido `Cancelado` (no un error); en la consulta figura `Cancelado` con `StockReleasePending` en `t`, y el stock del producto sigue igual que en el paso 1. **Marcar entregado** sobre ese pedido responde que ya está Cancelado.
4. Esperar a que termine el paso 2 y unos 2 minutos más, y repetir la consulta del paso 3 y la del paso 1. **Esperado:** `StockReleasePending` pasa a `f` y el stock del producto sube 1. En `docker compose logs worker --tail 20` figura `Pedido ... cancelado: se libero el stock que habia quedado pendiente`. El cobro no se devolvió de nuevo.

## 3. Registro de resultados

Cada escenario se comprueba de dos maneras: el test automático (sección 1) y la prueba manual con el sistema completo (sección 2). La columna *Manual* se completa con fecha y resultado cada vez que se corre; la verificación desde cero del 25/11 (checklist E2E, [verificacion.md](verificacion.md)) cubrió los escenarios que figuran con esa fecha.

| Escenario | Test automático | Manual | Fecha | Observado |
|---|---|---|---|---|
| 2.1 RabbitMQ caído | `OrderSagaRabbitTests`, `CheckoutAsyncTests` | OK | 25/11 | E2E #12: 503 y pedido Rechazado (BrokerNoDisponible); #13: el catálogo responde y `/health/ready` sigue en 200; #14: al volver, una compra se confirma |
| 2.2 Payments caído | `LastStockSagaTests`, `ResilienceTests`, `OrderSagaProcessorTests` | OK | 25/11, 28/11 y 04/12 | 25/11 (E2E #11): Rechazado (PagoNoDisponible) y el stock vuelve. 28/11: con 5 o más pedidos seguidos, resultado según lo esperado (circuit breaker abierto, pedidos rechazados sin esperar los timeouts y recuperación al volver Payments). 04/12, devolución al rechazar: con `payments` apagado, la web mostró el rechazo, el stock volvió y la base dejó el pedido `Rechazado / PagoNoDisponible`. Los logs del worker muestran 6 intentos de devolución en unos 70 s (el pedido original más las 5 reentregas del `x-delivery-limit`), alternando entre las dos réplicas, con el circuit breaker abriéndose, pasando a semiabierto y volviendo a abrirse. Con `payments` apagado el resultado fue el esperado (el mensaje termina en `orders.dead`); al volver `payments` antes de agotar las entregas, también el esperado (`orders.dead` queda en 0) |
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
| 2.13 Reinicio automático | Ninguno (solo manual) | OK | 04/12 | La política es `unless-stopped`. Con `docker exec mercadoya-api-1 sh -c "kill 1"` la api volvió sola a `Up (healthy)` en menos de 30 s y `RestartCount` dio 1. Con `docker kill` la api no volvió (se toma como parada manual), y `payments`, parado con `docker compose stop`, siguió detenido hasta el `start`. Reinicio de Docker Desktop: en el segundo intento, con `payments` recién recreado y sin otros proyectos de Docker, volvieron solos los 8 contenedores (`Up About a minute`, `CREATED` anterior al reinicio) y quedaron `healthy` los que tienen healthcheck. En el primer intento volvieron 7: `payments` quedó `Exited (128)` (sin el puerto 5003 publicado) mientras otro proyecto de Docker (`seat-reservation`) también arrancó; se sospecha que ocupó un puerto, pero no se comprobó. Después, ya levantado, `payments` quedó `unhealthy` por un error de DNS al resolver `postgres` hasta que se lo recreó con `docker compose up -d --force-recreate payments` |
| 2.14 Contraseña de RabbitMQ desde `.env` | Ninguno (solo manual) | OK | 04/12 | Con `RABBITMQ_PASSWORD=Otra.Clave-2026` y el volumen del broker vacío: la consola respondió 200 con la clave nueva y 401 con `mercadoya_dev`; api y worker quedaron `healthy` y una compra se confirmó. Con una contraseña con espacio, el contenedor de RabbitMQ no arrancó y el log dijo que la contraseña tiene caracteres no permitidos (se reinició en bucle por la política de reinicio). Al volver al valor por defecto, la consola respondió 200 con `mercadoya_dev` y los servicios quedaron `healthy` |
| 2.15 Textos con emojis | `TextLimitsApiTests`, `TextParityStoreTests`, `TextRulesTests`, `AdminOrderServiceTests` | OK | 04/12 | Se alineó el formulario web con la API (`charLength`). Pasos 1 a 3 en el navegador (web reconstruida con `docker compose up -d --build`): el contador cuenta emojis como 1 carácter y el botón/validación se habilitan igual que lo hace la API. Después, `checklist_e2e.py`: 36 de 36 OK |
| 2.16 Modo de respaldo `Sync` | `CheckoutServiceTests`, `CheckoutApiTests` | OK | 08/12 | En un sistema creado desde cero, con RabbitMQ detenido y sin worker: compra `Confirmado` en una sola respuesta (3 s la primera después de arrancar; las siguientes, 0,2 s), stock −1, reserva `Confirmada` y cobro `Aprobado`. Repetir la misma clave devolvió el mismo pedido. La compra de $ 9,99 quedó `Rechazado (PagoFallido)` y el stock volvió. Cancelar devolvió el cobro y el stock, y entregar también funcionó. En el navegador, una compra con retiro y otra con envío, las dos `Confirmado`. Al volver al modo normal, `checklist_e2e.py`: 36 de 36 OK. Con un RabbitMQ que no arranca, el compose de ese momento no levantaba ni la `api` ni la `web`; se corrigió el mismo día y se repitió la prueba. Con la contraseña inválida y ningún dato creado, `docker compose up -d payments web` dejó todo andando en 38 s y las mismas comprobaciones dieron bien; con un RabbitMQ colgado tardó 109 s. En modo normal y con RabbitMQ roto, el catálogo y el panel respondieron 200 y la compra, 503. Al volver, otra vez 36 de 36 |
| 2.17 Inventario caído al cancelar (stock pendiente) | `AdminOrderServiceTests`, `PendingStockReleaseSweeperTests`, `OrderStockReleasePendingTests` | OK | 12/12 | Con el sistema recién creado (`docker compose down -v`) y el producto retenido en la base: el pedido quedó `Cancelado` con `StockReleasePending` en `t` y, al soltar el bloqueo, el barredor lo bajó a `f` y el stock del producto subió de 29 a 30 |

La devolución al rechazar por `PagoNoDisponible` (nota de 2.2) se agregó después de la corrida del 28/11 y se comprobó el 04/12 con dos corridas: `payments` apagado todo el tiempo y `payments` que vuelve antes de agotar las entregas (ver la fila de 2.2).

Estado de la cola de errores al cerrar cada corrida: `orders.dead` debe estar en 0 (sección 4).

Para completar una fila pendiente: correr el escenario de la sección 2, anotar la fecha y escribir en *Observado* lo que se vio (estado final del pedido, stock, logs relevantes). Si el resultado no coincide con lo esperado, la fila se marca **Falla** y el hallazgo se agrega a [verificacion.md](verificacion.md) (sección 4, *Hallazgos*).

## 4. Cómo leer `orders.dead`

La cola `orders.dead` debería estar siempre en 0. Si aparece un mensaje, es un caso que la SAGA no pudo resolver sola:

- **JSON ilegible o pedido inexistente:** se descarta tras revisar el contenido en Management (*Get messages*).
- **Compensación que falló en las 6 entregas** (la primera y 5 reentregas): el pedido figura `Rechazado`, pero puede haber stock o un cobro sin devolver. Con Inventario y Payments funcionando, se vuelve a publicar el mensaje:
  1. En la cola `orders.dead`, *Get messages* y copiar el contenido (*Payload*).
  2. En el exchange `orders`, *Publish message* con routing key `order.requested` y ese contenido.
  3. El worker ve el pedido ya rechazado y repite solo la compensación: devuelve el stock y el cobro, sin reservar ni cobrar otra vez. Repetirla es seguro (es idempotente).
  4. Descartar el mensaje original (*Purge Messages* en `orders.dead`).
- **Reserva que no se pudo confirmar:** el pedido está `Confirmado` y el stock, descontado; solo falta la marca `Confirmada` de la reserva. Se arregla igual, volviendo a publicar el mensaje.
- **Base de datos caída durante todas las entregas:** el pedido sigue `Pendiente`. El barredor lo vuelve a publicar solo a los 2 min y, si pasaron 15, vence. El mensaje que quedó en `orders.dead` se descarta.

Liberar la reserva a mano (`POST /internal/v1/stock/reservations/{orderId}/release`) y descartar el mensaje no alcanza, porque no devuelve el cobro. Comprobado el 08/12 con un cobro que se había aplicado sin que llegara la respuesta: después de liberar la reserva seguía `Aprobado`; al volver a publicar el mensaje pasó a `Reembolsado`.
