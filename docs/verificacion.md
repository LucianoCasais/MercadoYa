# Verificación de los indicadores del acta

Evidencia de que el sistema cumple los indicadores del acta. Cada fila dice cómo se comprobó y qué resultó.
El procedimiento de las pruebas de caída está en [pruebas-de-fallo.md](pruebas-de-fallo.md).

**Última verificación desde cero: 12/12/2026** (sección 4.7). Las anteriores fueron el 25/11, el 27/11, el 07/12, el 08/12 y el 09/12.

## 1. Indicadores

| Indicador | Cómo se verificó | Resultado |
|---|---|---|
| 100 % de los entregables principales | Checklist E2E (sección 3) | 36 de 36 comprobaciones OK por script (API y base), corrida el 05/12 después de los últimos cambios (reinicio automático de los contenedores, contraseña de RabbitMQ, largos de texto y control del NUL en el catálogo) y otra vez después de las correcciones de la prueba exploratoria del mismo día (sección 4); repetida el 07/12 con la preparación de Payments al arrancar y, el mismo día, desde cero con las últimas correcciones (sección 4.2), y el 08/12, tres veces desde cero: con las correcciones de Pedidos, con las de ese día y con el cambio del compose (secciones 4.3 y 4.4), el 09/12, la prueba final desde cero con el último código (sección 4.5), y el 12/12, otra vez desde cero con la corrección del último hallazgo (sección 4.7); y los 4 puntos visuales OK en el navegador (sección 3.1) |
| Al menos 20 productos en el catálogo de prueba | Seed de la base al arrancar de cero | 24 productos, 126 categorías |
| Catálogo en menos de 3 s | Carga completa de la página en el navegador (sección 1.1) y `GET /api/v1/products` | Mediana **0,3 s** sin límite de red, **1,0 s** en 4G y **2,5 s** en 4G lento (12/12, sistema creado desde cero; el 08/12 había dado 0,2 s, 1,0 s y 2,6 s). La API sola: 887 ms recién levantada, 35 ms desde la caché |
| Compra en no más de 5 pasos | Recorrido del checkout en el navegador | 5 pasos o menos, comprobado en el navegador (sección 3.1) |
| 100 % de las funciones admin restringidas al rol admin | `tests/e2e/verificar_permisos.py` contra el sistema levantado (sección 1.2) y `SecurityTests` en `dotnet test` (los 21 endpoints con cada rol) | **11 de 11** endpoints de admin (03/12; repetido el 05/12, el 07/12, el 08/12, el 09/12 y el 12/12): 401 sin token o con token falsificado, 403 para cliente y worker, y solo el admin entra. Los 3 internos solo aceptan al worker |
| Cobertura de backend ≥ 40 % | `dotnet test` con coverlet y reportgenerator, sin contar el código generado (08/12) | **96,6 %** de líneas y 91,4 % de ramas. Contando el código generado: 78,4 % |
| 0 errores críticos abiertos | Pruebas de fallo, E2E, prueba exploratoria, prueba general, revisión de las correcciones, revisión final, prueba final y regresión con la última corrección (secciones 4.1 a 4.7) | Ninguno crítico. Los veinte hallazgos están resueltos; el último, el de la cancelación cuando Inventario falla después de devolver el cobro, se corrigió el 12/12 (secciones 4 y 4.6) |

### Cobertura por proyecto (08/12/2026, 807 tests)

| Proyecto | Sin código generado | Contando el código generado |
|---|---|---|
| Inventario / Shared | 100 % | 100 % |
| Payments | 98,5 % | 50,1 % |
| Catálogo | 98,8 % | 91,2 % |
| API | 98,5 % | 98,5 % |
| Pedidos | 96,8 % | 76,3 % |
| Worker | 76 % | 76 % |
| **Total** | **96,6 %** (91,4 % de ramas) | 78,4 % (74,3 % de ramas) |

El código generado es el que escribe el compilador en `obj/`: las clases de gRPC a partir de `payments.proto` (el servidor en Payments y el cliente en Pedidos) y el regex de las rutas de imagen en Catálogo. No lo escribimos nosotros, así que no tiene sentido medirlo. [`tests/coverage.runsettings`](../tests/coverage.runsettings) deja afuera todo lo que está en `obj/` y lo marcado con `[GeneratedCode]`.

Total: **807 tests, todos correctos** (08/12/2026, `dotnet test`, 50 s). La tabla se midió ese día con esos mismos tests. Con la corrección de la sección 4.6 (12/12) se sumaron 25 tests y `dotnet test` dio **832 de 832**; la cobertura no se volvió a medir. Las mediciones anteriores son del 07/12 (796 tests, 96,7 %) y del 04/12 (683 tests, 95,6 %); los 124 que se sumaron desde el 04/12 cubren las correcciones de la sección 4, los largos de texto, el orden de la cancelación y el bloqueo del worker. Para generar el reporte, desde la raíz del repo (`reportgenerator` se instala con `dotnet tool install -g dotnet-reportgenerator-globaltool`; si quedó una carpeta `coverage/raw` de antes, hay que borrarla, porque junta todas las corridas que encuentra):

```bash
dotnet test tests/MercadoYa.Tests --settings tests/coverage.runsettings --collect "XPlat Code Coverage" --results-directory coverage/raw
reportgenerator -reports:"coverage/raw/**/coverage.cobertura.xml" -targetdir:coverage/report -reporttypes:"Html;TextSummary"
```

El reporte queda en `coverage/report/index.html` (la carpeta `coverage/` está en `.gitignore`).

### 1.1 Tiempo de carga del catálogo (última medición: 08/12/2026)

Se mide lo que ve el usuario: desde que pide `http://localhost:3000/tienda` hasta que el catálogo se ve con productos. Incluye HTML, JS, arranque de Angular, consulta de sesión a Keycloak y respuesta de la API. La web deja la marca `performance.mark('catalogo-visible')` y la muestra en la consola del navegador (`[MercadoYa] Catálogo visible en … ms`). El script abre la página en Edge sin ventana, con la caché vacía y sin sesión, 5 veces por cada red:

```bash
node tests/e2e/medir_carga.mjs
```

| Red (perfiles de DevTools) | Mediana 12/12 (sistema creado desde cero) | Mediana 08/12 (sistema creado desde cero) | Mediana 30/11 (con las 12 ilustraciones de la página) | Mediana 26/11 (sin imágenes) | Antes de las mejoras |
|---|---|---|---|---|---|
| Sin límite | 266 ms | 219 ms | 427 ms | 207 ms | 219 ms |
| 4G (9 Mbps, 60 ms) | 1027 ms | 1002 ms | 1047 ms | 989 ms | 1400 ms |
| 4G lento (1,6 Mbps, 150 ms) | **2525 ms** | 2587 ms | 2568 ms | 2270 ms | **4896 ms** (no cumplía) |

Cada fila es la mediana de 5 corridas con la caché vacía y sin sesión (valor "medido por la página"). Las ilustraciones y la tipografía Inter suman unos 300 ms en 4G lento, y el objetivo de 3000 ms se sigue cumpliendo con unos 475 ms de margen (12/12). Si se agregan más imágenes o más peso a la portada, hay que volver a medir.

La primera medición mostró dos problemas en redes lentas, que se corrigieron:

- **La app se descargaba dos veces.** Para saber si había sesión, Keycloak redirigía toda la página y volvía. Ahora la consulta se hace en un iframe oculto (`silent-check-sso.html`).
- **nginx no comprimía.** Se activó gzip, y el JS principal pasó de 277 KB a 86 KB.

### 1.2 Permisos de los endpoints de admin (03/12/2026)

Script que lee del Swagger todos los endpoints y los llama con cada tipo de usuario. Si se agrega un endpoint, queda incluido sin cambiar el script. Usa ids que no existen y cuerpos vacíos, así que no modifica datos:

```bash
python tests/e2e/verificar_permisos.py
```

| Endpoint | Sin token | Token falsificado | Cliente | Worker | Admin |
|---|---|---|---|---|---|
| `GET /api/v1/admin/orders` | 401 | 401 | 403 | 403 | 200 |
| `GET /api/v1/admin/orders/{id}` | 401 | 401 | 403 | 403 | 404 (id inexistente) |
| `GET /api/v1/admin/orders/{id}/history` | 401 | 401 | 403 | 403 | 404 (id inexistente) |
| `PATCH /api/v1/admin/orders/{id}/status` | 401 | 401 | 403 | 403 | 400 (cuerpo vacío) |
| `GET /api/v1/admin/products` | 401 | 401 | 403 | 403 | 200 |
| `POST /api/v1/admin/products` | 401 | 401 | 403 | 403 | 400 (cuerpo vacío) |
| `GET /api/v1/admin/products/{id}` | 401 | 401 | 403 | 403 | 404 (id inexistente) |
| `PUT /api/v1/admin/products/{id}` | 401 | 401 | 403 | 403 | 400 (cuerpo vacío) |
| `DELETE /api/v1/admin/products/{id}` | 401 | 401 | 403 | 403 | 404 (id inexistente) |
| `PATCH /api/v1/admin/products/{id}/stock` | 401 | 401 | 403 | 403 | 400 (cuerpo vacío) |
| `GET /api/v1/admin/products/{id}/stock/history` | 401 | 401 | 403 | 403 | 404 (id inexistente) |

Los endpoints internos del worker (`POST /internal/v1/stock/reservations`, `.../{orderId}/confirm` y `.../{orderId}/release`) se prueban al revés: responden 401 sin token o con token falsificado, 403 para cliente y admin, y solo el worker entra.

## 2. Arranque desde cero

`docker compose down -v` y `docker compose up -d --build`: todo levantó sano en 63 s (27/11; el 25/11, 53 s; con la construcción en caché, 46 s el 07/12 y entre 41 y 47 s el 08/12), con las 2 réplicas del worker y la web en `http://localhost:3000`. Nació solo:

- Base `mercadoya`: 7 tablas (4 del esquema `catalogo` y 3 de `pedidos`), 24 productos y 126 categorías. Base `payments`: su tabla.
- Keycloak: realm `mercadoya`.
- RabbitMQ: cola `orders` con DLX y `orders.dead`, y 2 consumidores.

## 3. Checklist E2E

Se corrió con un script que inicia sesión igual que la web (Authorization Code + PKCE con redirect a `:3000`) y verifica cada resultado contra la API y la base. Para repetirla, con el sistema levantado (`docker compose up -d --build`):

```bash
python tests/e2e/checklist_e2e.py
```

Solo usa Python 3 sin paquetes extra y tarda unos 2 minutos. Crea productos y pedidos de prueba y detiene unos segundos Payments y RabbitMQ (al terminar los vuelve a levantar). Sale con código 1 si alguna comprobación falla. Última corrida: 12/12/2026, 36 de 36 OK sobre un sistema creado desde cero con la corrección del último hallazgo (sección 4.7). La del 09/12 dio lo mismo, antes y después de probar el modo de respaldo. Las del 07/12 y el 08/12 dieron lo mismo, también sobre el sistema reconstruido con `docker compose up -d --build` y los datos de las corridas anteriores. El 05/12, la primera corrida después de reconstruir dio 35 de 36: el punto 14 salió `PagoNoDisponible` por la primera llamada lenta a Payments, corregida el 07/12 (sección 4).

Para repetirla a mano conviene este orden, porque algunos puntos dependen de datos de los anteriores:

1. Crear el producto de **$ 9,99** (admin) antes de la prueba del pago rechazado, y comprar **una sola unidad** (dos suman $ 19,98 y se aprueban).
2. Hacer **dos compras normales** antes de probar Entregado y Cancelado (hacen falta dos pedidos Confirmados).
3. Después de volver a levantar Payments, **esperar unos 30 s**: el circuit breaker queda abierto ese tiempo y un pedido inmediato saldría `PagoNoDisponible`.

| # | Punto | Resultado esperado y observado |
|---|---|---|
| 1 | Catálogo sin sesión, búsqueda, paginación, detalle (precio, stock, descripción) y web en `:3000` | 24 productos; las rutas de Angular responden |
| 1b | Carga del catálogo < 3 s (acta) | 887 ms recién levantado, 35 ms desde la caché |
| 2 | Comprar sin sesión | 401 |
| 3 | Compra normal | 202 Pendiente → Confirmado; el stock baja 1; el pedido guarda la forma de entrega y el contacto; sin datos de entrega la API responde 400 y no mueve el stock |
| 4 | Cliente en el admin | 403 |
| 5 | Compra de $ 9,99 (una unidad) | Rechazado (PagoFallido); el stock vuelve |
| 6 | El admin ve los pedidos | Con su estado, la forma de entrega, el teléfono y el email |
| 7 | Alta, edición y baja de un producto | La tienda refleja cada cambio |
| 8 | Ajuste de stock +5 | Cambia el stock, queda el movimiento `Ajuste` y el historial de stock lo muestra primero, firmado por el admin y con el stock que quedó |
| 9 | Entregado y Cancelado | Cancelar libera el stock; un pedido Entregado ya no se puede cancelar (409); cancelar sin motivo da 400; el historial dice quién canceló y por qué |
| 10 | Dos compras del último stock | Una Confirmada y una Rechazada (SinStock); stock 0 |
| 11 | Payments caído | Rechazado (PagoNoDisponible); el stock vuelve |
| 12 | RabbitMQ caído | 503 y el pedido queda Rechazado (BrokerNoDisponible) |
| 13 | Catálogo con los dos caídos | Responde, y `/health/ready` sigue en 200 (RabbitMQ no entra en el health a propósito: el catálogo y el admin no dependen de él) |
| 14 | Al volver a levantar todo | Una compra se confirma otra vez; `/health/ready` 200 |
| 15 | CorrelationId | El `X-Correlation-Id` de la compra 3 aparece en `api`, `worker` y `payments` (`docker compose logs api worker payments`, buscar el id) |

### 3.1 Puntos que se confirman en el navegador

Lo visual que el script no puede mostrar, comprobado a mano en `http://localhost:3000`:

| # | Qué mirar | Resultado | Cuándo |
|---|---|---|---|
| 2 | El checkout sin sesión redirige al login de Keycloak | OK | 25/11 a mano; 27/11 con un recorrido automático en Edge |
| 3 | La compra se completa en 5 pasos o menos | OK | 25/11 a mano; 27/11 con un recorrido automático en Edge |
| 4 | `/admin` con un cliente muestra la pantalla 403 | OK | 25/11 a mano; 27/11 con un recorrido automático en Edge |
| 5 | Tras el rechazo, el carrito recupera los productos | OK | 25/11 a mano; 27/11 con un recorrido automático en Edge |

## 4. Hallazgos

Ninguno es crítico y los veinte están corregidos. El último en cerrarse fue el de la cancelación cuando Inventario falla después de devolver el cobro (12/12, sección 4.6).

| Hallazgo | Gravedad | Estado |
|---|---|---|
| La búsqueda no ignoraba las tildes ("cafe" daba 0 resultados) | Menor | Corregido el 26/11: la búsqueda de la tienda y la del panel ignoran mayúsculas y tildes con `translate()` de PostgreSQL, sin cambiar el esquema (`SearchText`, con tests). El punto 13 de la checklist ahora busca "cafe" sin tilde |
| Un carácter NUL respondía 500 en el catálogo: la búsqueda pública (`GET /api/v1/products?search=%00`, sin sesión), la del panel y el nombre o la descripción al crear o editar un producto. PostgreSQL no guarda el NUL ni lo acepta como parámetro (error 22021). Lo señaló Diego al revisar los largos de texto de Pedidos | Menor | Corregido el 05/12: las dos búsquedas (`SearchText.Problem`) y `ProductRules` rechazan el NUL y los demás caracteres de control con 400 (`PgText.IsSafe`), y los largos se cuentan en caracteres como la base (`PgText.Length`): un nombre de 150 emojis ya no se rechaza. Tests en `CatalogApiTests`, `ProductRulesTests` y `SearchTextTests`; comprobado también contra la API levantada |
| Dos admins que editaban el mismo producto: el segundo pisaba el cambio del primero sin aviso. La concurrencia optimista con `xmin` solo cubría los milisegundos entre leer y guardar dentro de la misma request, aunque [catalogo-er.md](catalogo-er.md) decía que el segundo recibía 409. Reproducido con la API levantada: se perdió el precio que había guardado el primero | Media | Corregido el 05/12: cada producto del panel trae `version` (huella de los datos editables, sin el stock); la web la devuelve al guardar y la API la compara con la fila bloqueada (`SELECT … FOR UPDATE`). Si otro admin lo cambió, responde 409 y no pisa nada; una venta en el medio no molesta. Tests en `CatalogApiTests` (dos admins, cinco ediciones simultáneas, baja en el medio, venta en el medio) y `ProductRulesTests`; comprobado con la API levantada |
| Un ajuste de stock con `delta` = -2147483648 respondía 500: `Math.Abs(int.MinValue)` desborda | Menor | Corregido el 05/12: se compara el rango sin `Math.Abs` y responde 400. Test con `int.MinValue` e `int.MaxValue` |
| Un precio mayor al máximo ($ 100.000.000) se rechazaba con "El precio debe ser mayor a 0." | Menor | Corregido el 05/12: mensaje propio ("El precio admite hasta $ 100.000.000."). Test en `ProductRulesTests` |
| `POST /api/v1/orders` con `"items": [null]` respondía 500 (`NullReferenceException` al leer el producto de una línea nula). Lo encontró Luciano al revisar la parte de Pedidos | Menor | Corregido el 05/12: `CheckoutService.Normalize` rechaza la línea vacía con 400. Tests unitarios y de API |
| Dos líneas del mismo producto con cantidad 2147483647 respondían 500: la suma de cantidades desbordaba un `int` (`OverflowException`). Se encontró al corregir el anterior | Menor | Corregido el 05/12: las cantidades se suman como `long` y se compara con el máximo por producto (99), así que responde 400. Tests unitarios y de API |
| La primera llamada a Payments después de que arrancaba tardaba de 3,2 a 5,6 s (05/12; las siguientes, milisegundos). Si pasaba de 5 s, el timeout por intento la cortaba, la prueba del circuit breaker fallaba y el breaker quedaba abierto 30 s más, así que las compras de ese rato salían `PagoNoDisponible`. Pasó una vez en el punto 14 de la checklist, en la primera corrida después de reconstruir | Menor | Corregido el 07/12: Payments se prepara al arrancar (modelo de EF Core, conexión a la base y claves de Keycloak) antes de empezar a escuchar, y `/health/ready` responde 503 hasta que termina (`PaymentsWarmup`, [grpc-pagos.md](grpc-pagos.md), sección 5.2). Medido con el mismo programa y la máquina sin otra carga: la primera llamada bajó de 1,07–1,28 s a 0,14–0,16 s (5 reinicios de cada versión), y dio 0,16 y 0,21 s después de detener y arrancar todo el sistema. Tests en `PaymentsWarmupTests`; también se arrancó con Keycloak y con PostgreSQL apagados |
| Cancelar un pedido de varios productos mientras otros clientes compraban los mismos podía responder 503. La reserva bloquea los productos en orden de id, pero la devolución los bloqueaba en el orden en que los encontraba: una compra y una cancelación podían quedar esperándose entre sí y PostgreSQL cortaba una (interbloqueo, error 40P01). El pedido seguía Confirmado con el cobro ya devuelto hasta que el admin reintentaba, y alguna compra válida salía `StockNoDisponible`. Con todos los pedidos sobre los mismos 6 productos fallaron entre 1 de 180 y 5 de 60 cancelaciones (1 cancelación y 4 compras a la vez), entre 19 y 32 de 80 (2 y 6) y hasta 48 de 80 (8 y 14) | Media | Corregido el 07/12: la devolución bloquea los productos en el mismo orden que la reserva (`StockService.ReleaseAsync`; [catalogo-er.md](catalogo-er.md), sección 4). Test contra PostgreSQL real en `StockConcurrencyTests` (24 cancelaciones y 24 compras a la vez), que con la sentencia anterior falló en las 8 corridas. Con la API levantada se repitieron las mismas cargas y otras mayores (hasta 12 cancelaciones y 20 compras a la vez): 900 cancelaciones, todas 200, y ningún interbloqueo en el log de PostgreSQL |
| Detalles del panel de productos y de la tienda. En el panel: al guardar, cancelar o volver del historial se perdían la búsqueda y la página; **Productos** en el menú no quitaba la búsqueda; si una búsqueda tardaba, su respuesta pisaba a la de la siguiente; el aviso "se creó correctamente" volvía al recargar; el error del ajuste de stock seguía a la vista al corregir el número, y el ejemplo de imagen no existía. Buscar más de 100 caracteres decía "Revisá los datos marcados", y una página de la tienda que no existe decía que no había productos a la venta | Menor | Corregido el 07/12: el listado se guía por la URL, como la tienda, y el formulario y el historial vuelven a la misma búsqueda y página; los mensajes dicen qué pasó y cómo seguir. Comprobado en Edge con un recorrido automático (35 comprobaciones del listado y 54 del panel completo). El ejemplo de imagen tiene un test que comprueba que el archivo existe |
| El cliente confirma un total y se le cobra otro si el precio cambia con el producto en el carrito: el carrito guarda el precio del momento en que se agregó y la API cobra el actual, sin avisar | Media | Corregido el 07/12: el pedido puede llevar `expectedTotalCents`; si no coincide con los precios actuales la API responde 409 (`code: PriceChanged`, con el total actual) sin crear ni cobrar nada. La web actualiza los precios del carrito al entrar al checkout y ante ese 409, y al agregar otra unidad el carrito toma el precio vigente. Un reintento de un pedido ya creado devuelve ese pedido aunque el precio haya cambiado. Tests unitarios y de API |
| La cancelación no es todo o nada: se devuelve el cobro y después se libera el stock y se confirma el cambio. Si en el medio se corta la conexión del admin o falla la devolución del stock, el pedido sigue Confirmado con el cobro devuelto, y se lo puede marcar Entregado. Reintentar la cancelación lo deja bien | Media → Menor | Corregido el 07/12 el corte de conexión: desde la devolución hasta confirmar el cambio ya no se usa el token de la request, así que la cancelación termina aunque el admin cierre la pestaña (tests con el token cancelado a mitad de camino). Corregido el 12/12 el caso en que Inventario falla después de devolver el cobro: el pedido se cancela igual y queda marcado `StockReleasePending`, y el worker libera el stock apenas Inventario responde ([secuencia-checkout-saga.md](secuencia-checkout-saga.md), 5.4; sección 4.6). Ya no puede quedar un pedido Confirmado con el cobro devuelto por ese motivo |
| En el modo de respaldo `Sync`, si Payments no responde a tiempo pero igual cobró, el pedido queda Rechazado (`PagoNoDisponible`) sin pedir la devolución. En `Async`, el modo con el que se levanta el sistema, la devolución se pide siempre | Menor | Corregido el 07/12: en `Sync`, si Payments no responde se libera el stock y se pide la devolución (idempotente: no devuelve si no hubo cobro), como hace la SAGA; si Payments sigue caído queda en el log para revisar a mano. Además, una vez creado el pedido el checkout `Sync` ya no usa el token de la request, para que una desconexión del cliente no lo deje a medias. Tests unitarios |
| Detalles de la tienda y del panel de pedidos: el aviso de un producto que se dio de baja muestra su número y no su nombre; escribir en el buscador y tocar **Carrito** enseguida devuelve al catálogo; la "última actualización" del detalle no cambia al cancelar; **Pedidos** en el menú no quita el filtro por estado, y si un filtro tarda, su respuesta pisa a la del siguiente | Menor | Corregido el 07/12: el aviso muestra el nombre del producto y cómo seguir, la búsqueda pendiente se descarta si el usuario ya cambió de pantalla, el listado de pedidos sigue la URL (**Pedidos** vuelve a "Todos"), descarta la respuesta vieja y, tras cambiar un pedido, vuelve a pedir la lista para actualizar la fecha |
| Un token vencido se seguía aceptando 5 minutos más, en la API y en Payments: .NET tolera por defecto esa diferencia de reloj y el código no la acotaba. Un token duraba 10 minutos y no 5, así que un usuario dado de baja o sin su rol seguía entrando el doble de lo que dicen [keycloak.md](keycloak.md) y [componentes-spof-cap.md](componentes-spof-cap.md). El test usaba un token vencido hacía 10 minutos y no lo detectaba | Menor | Corregido el 08/12: la tolerancia es de 30 s (`ClockSkew` en `AddKeycloakAuth`). Medido con el sistema levantado, consultando cada 5 s: antes la API rechazaba el token a los 302 s de vencido; ahora, a los 32 s. Los tests de la API y de Payments usan un token vencido hace 1 minuto |
| La reserva de stock informaba como "ya reservado" cualquier error de la base al guardarla, y no solo la reserva repetida. Con un error de datos, el worker habría cobrado un pedido sin stock descontado. No se vio en ninguna prueba: los datos llegan validados, y un corte de la base ya respondía 503 | Menor | Corregido el 08/12: solo la clave repetida cuenta como ya reservado (`StockService.ReserveAsync`); cualquier otro error hace fallar la reserva. Test sobre PostgreSQL real en `StockServiceTests` |
| Con una sola unidad, la ficha del producto, el formulario y los avisos del panel decían "1 unidades" | Menor | Corregido el 08/12; comprobado en Edge |
| Con un RabbitMQ que no arranca, `CHECKOUT_MODE=Sync` no alcanzaba para levantar el sistema: en el compose la API espera a que RabbitMQ esté sano, así que `docker compose up -d` terminaba con `dependency failed to start` y no arrancaban ni la API ni la web. Es justo el caso para el que existe el modo de respaldo | Media | Corregido el 08/12: en el compose, RabbitMQ es una dependencia opcional de la API (`required: false`, Docker Compose 2.20 o posterior). El modo de respaldo se levanta con un solo comando, probado con un RabbitMQ que no arranca ([README](../README.md); [pruebas-de-fallo.md](pruebas-de-fallo.md), 2.16) |
| Si el stock de un producto baja mientras está en el carrito, al entrar al checkout la cantidad se ajusta a lo que queda sin avisar (por ejemplo, de 3 a 1). El resumen del paso 4 y el cobro son por la cantidad nueva, pero el cliente puede no notar el cambio. Apareció con la actualización de precios del 07/12: antes, ese pedido se rechazaba por falta de stock y la web lo explicaba | Menor | Corregido el 08/12: al actualizar el carrito, la web avisa qué línea cambió de cantidad ("Queda 1 unidad de …: ajustamos la cantidad") y pide confirmar de nuevo; si el producto se quedó sin stock no se ajusta y la compra se rechaza con su aviso de siempre. Se comprobó compilando la web; no hay tests de la web (limitación conocida) |
| Al escribir en el buscador desde otra pantalla (por ejemplo, el carrito), lo que se tipea justo mientras carga el catálogo no se busca: la caja dice "arroz" y los resultados son los de "arr". Depende del momento exacto y se arregla con la siguiente tecla. Apareció con la corrección del buscador del 07/12 | Menor | Corregido el 08/12: la búsqueda pendiente solo se descarta si el usuario se fue a una pantalla que no es el catálogo; si la pantalla nueva es el catálogo, se busca lo último que escribió |

### 4.1 Prueba exploratoria (05/12/2026)

Además de los tests, el checklist y el script de permisos, se probaron a mano casos borde contra la API levantada, sobre todo en catálogo, inventario y los endpoints internos de stock:

- **Catálogo público:** página 0, negativa, la máxima de `int` y fuera de rango; `pageSize` excesivo; búsquedas con `%`, `_`, `\`, comillas, espacios, emojis, tildes, NUL, controles, UTF-8 inválido y largos de 100 y 101 caracteres; ids inexistentes o que no son números; método no permitido y `/api/v2`.
- **Admin de productos:** cuerpo vacío, JSON roto, `null`, arreglo y `text/plain`; números como texto, con decimales o fuera de `long`; precio 0, máximo y máximo + 1; categoría inexistente; nombres con espacios, NBSP, NUL, surrogates sueltos y 150 o 151 emojis; descripción de 2000 emojis; imágenes `javascript:`, `data:`, `ftp:`, rutas con `..`, mayúsculas o espacios raros, y URLs de 500 y 501 caracteres; stock inicial negativo o mayor al máximo; baja repetida y de un inexistente; dos admins sobre el mismo producto.
- **Ajuste de stock e historial:** `delta` 0, ±100.001, máximo y mínimo de `int`, que deja el stock negativo, como texto o con decimales; historial con páginas fuera de rango y producto inexistente.
- **Endpoints internos:** reservas vacías, con ítem nulo, cantidad 0 o la máxima de `int`, producto repetido, inexistente o inactivo; confirmar y liberar repetidos, con motivo en minúsculas o vacío, y sobre una reserva ya liberada.
- **Seguridad:** token con `alg: none`, token del realm `master` y CORS desde un origen ajeno.

Todo respondió lo esperado salvo los tres hallazgos de la tabla corregidos el 05/12. Los números enviados como texto (`"priceCents": "100"`) se aceptan porque ASP.NET Core lee así los números por defecto (`JsonSerializerDefaults.Web`): es el comportamiento estándar del framework, no un error.

### 4.2 Prueba general (07/12/2026)

Con la suite en verde se buscaron errores que los tests no cubren. De acá salieron seis hallazgos de la tabla, desde el 503 al cancelar hasta los detalles de la tienda y del panel de pedidos. Después de corregir los dos primeros se repitieron todas las pruebas; las dos primeras de esta lista, sobre un sistema creado desde cero en un proyecto de Docker aparte:

- **Arranque y verificaciones:** todo sano en 46 s; checklist 36 de 36, permisos 11 de 11, contrato OpenAPI e idempotencia OK, y catálogo visible en 0,2 s sin límite de red, 1,0 s en 4G y 2,6 s en 4G lento.
- **Caídas con tráfico:** compras (8 a la vez) y cancelaciones (2 a la vez) sin parar mientras se cortaban, de a uno, los workers (hasta quedar sin ninguno), RabbitMQ, PostgreSQL, Payments y la API. De 8.859 compras aceptadas y 187 cancelaciones no se perdió ni se duplicó ninguna, `orders.dead` quedó vacía y, al cruzar pedidos, cobros, reservas y stock, todo coincidió.
- **Muchos a la vez sobre los mismos productos:** compras, reintentos con la misma clave, ajustes, ediciones, entregas y cancelaciones simultáneas. No hubo ningún 5xx y el stock cerró al detalle.
- **Requests mal formadas:** 120 casos borde por HTTP, ninguno con 5xx.
- **La web en Edge, sin ventana:** recorridos automáticos como visitante, cliente y admin, con precios, stock y productos que cambian mientras el cliente compra.

### 4.3 Revisión de las correcciones de Pedidos (08/12/2026)

Los otros cuatro hallazgos de la prueba general se corrigieron el mismo 07/12 (el de la cancelación, en parte). Al día siguiente se repitieron las pruebas con el sistema reconstruido: 806 tests, checklist 36 de 36, permisos 11 de 11, contrato OpenAPI e idempotencia OK. Además:

- **Precio que cambia:** en Edge, si el precio cambia en el paso 4, la web avisa, muestra el total nuevo y no se crea ningún pedido; al confirmar de nuevo se cobra ese total.
- **Cancelación con la conexión cortada:** de 120 cancelaciones cortadas entre 1 y 60 ms después de enviarlas, 108 se completaron y 12 no llegaron a empezar. Ninguna quedó a medias (antes de la corrección, 4 de 40).
- **Modo `Sync`, sin workers:** de 60 compras con la conexión cortada, 43 terminaron Confirmadas, con su cobro y su reserva, y 17 no llegaron a crearse. La devolución cuando Payments cobra tarde no se pudo provocar con el sistema levantado: la cubren los tests unitarios.
- **Panel de administración en Edge:** 54 de 54 comprobaciones, y el listado de pedidos vuelve a "Todos" y descarta las respuestas viejas.
- **Sistema creado desde cero,** en un proyecto de Docker aparte: todo sano en 47 s; checklist 36 de 36, colección de Postman 37 de 37 (corrida con un script), permisos 11 de 11, contrato OpenAPI e idempotencia OK, y catálogo visible en 0,2 s sin límite de red, 1,0 s en 4G y 2,6 s en 4G lento.
- **Modo de respaldo con un RabbitMQ que no arranca:** comprar, rechazar un pago, cancelar con devolución y entregar funcionaron sin RabbitMQ ni worker ([pruebas-de-fallo.md](pruebas-de-fallo.md), 2.16).

De acá salieron los tres últimos hallazgos de la tabla. Los tres están resueltos.

### 4.4 Revisión final del código y de los documentos (08/12/2026)

Se comparó cada documento de catálogo, inventario, pagos, seguridad y los compartidos con el código, la base y el sistema levantado. De acá salieron otros tres hallazgos del 08/12, los tres corregidos: el token vencido, la reserva que no se guarda y los textos de una sola unidad. Además:

- **Cola de errores:** el procedimiento escrito para un mensaje en `orders.dead` devolvía el stock, pero no el cobro. Se reprodujo con Payments apagado y un cobro que había quedado aplicado, y se corrigió: se vuelve a publicar el mensaje y el worker devuelve los dos ([pruebas-de-fallo.md](pruebas-de-fallo.md), sección 4).
- **Sistema creado desde cero con estas correcciones,** en un proyecto de Docker aparte: todo sano en 41 s; checklist 36 de 36, colección de Postman 37 de 37, permisos 11 de 11, contrato OpenAPI e idempotencia OK, y catálogo visible en 0,2 s sin límite de red, 1,0 s en 4G y 2,6 s en 4G lento. Los 807 tests, todos correctos.
- **Modo de respaldo con un solo comando:** después de hacer opcional a RabbitMQ para la API en el compose, se repitió todo desde cero. Con un RabbitMQ que no arranca, el sistema quedó andando en 38 s y se pudo comprar, rechazar un pago, cancelar con devolución y entregar. En modo normal, todo sano en 47 s; checklist, Postman, permisos, contrato OpenAPI e idempotencia dieron lo mismo que en el punto anterior, y el catálogo se vio en 0,2, 1,0 y 2,5 s. Docker Compose 2.19 rechaza el archivo y 2.21 lo acepta.

### 4.5 Prueba final desde cero (09/12/2026)

Con el último código de `dev` (`5b24128`, que suma las correcciones de Pedidos y de la tienda del 08/12), en un proyecto de Docker aparte. No apareció ningún hallazgo nuevo.

- **Tests:** 807 de 807 (`dotnet test`, 50 s).
- **Arranque:** todo sano en 45 s, con 24 productos, 126 categorías y ningún pedido.
- **Comprobaciones por script:** checklist 36 de 36, colección de Postman 37 de 37, permisos 11 de 11, y contrato OpenAPI e idempotencia OK. Catálogo visible en 0,2 s sin límite de red, 1,0 s en 4G y 2,5 s en 4G lento.
- **Correcciones de Pedidos y de la tienda, en Edge (12 de 12):**
  - Con 3 unidades en el carrito y el stock bajado a 1, al entrar al checkout la web avisa "Queda 1 unidad de …: ajustamos la cantidad" y el resumen pasa a 1 producto. La compra se confirmó por esa unidad.
  - La entrega se ve "Envío a domicilio: dirección", sin espacio antes de los dos puntos, en el resumen y en el seguimiento.
  - El buscador busca lo último que se escribió aunque el catálogo esté cargando, y escribir y tocar **Carrito** enseguida sigue llevando al carrito.
  - Con un solo pedido, el panel dice "1 pedido".
- **Modo de respaldo:** con un RabbitMQ que no arranca, `docker compose up -d payments web` levantó la API y la web, y se pudo comprar, rechazar un pago, cancelar con devolución y entregar. Al volver al modo normal, checklist 36 de 36.
- **Colección de Postman:** la primera corrida dio 34 de 37, sin error de la API. La colección tomaba el primer producto del catálogo, y ese había quedado sin stock por la compra de prueba en Edge. Se corrigió: ahora toma el primero con stock y con un precio que el cobro simulado acepta, así que también anda sobre una base ya usada.

### 4.6 Corrección del último hallazgo: cancelar con Inventario caído (12/12/2026)

Antes, si Inventario fallaba después de que la cancelación devolvió el cobro, la transacción se descartaba: el pedido seguía Confirmado con la plata devuelta, y alguien podía marcarlo Entregado. Ahora, apenas se devuelve el cobro, el pedido se confirma como **Cancelado** con la marca `StockReleasePending` y recién después se libera el stock; si Inventario falla, el barredor del worker lo libera cuando responde. De paso, el bloqueo del pedido se suelta antes y la ventana en que puede quedar Confirmado con el cobro devuelto se reduce a los milisegundos entre la respuesta de Pagos y el commit (diseño en [secuencia-checkout-saga.md](secuencia-checkout-saga.md), 5.4, y [pedidos-er.md](pedidos-er.md), sección 2).

- **Base de datos:** nueva columna `Order.StockReleasePending` (por defecto `false`), restricción `ck_order_stockpending` (la marca solo puede estar en un pedido Cancelado) e índice parcial `ix_order_stockrelease`. El script se aplicó sobre un PostgreSQL 16 real: se comprobó que la base rechaza la marca en un pedido Confirmado y que la lista y la baja que usa el worker devuelven y limpian solo lo marcado (la baja repetida no afecta ninguna fila).
- **Tests:** 832 de 832 (`dotnet test`, 59 s), 25 más que antes de la corrección. Los nuevos son: el servicio de cancelación (el pedido ya está confirmado como Cancelado cuando se llama a Inventario; queda con la marca si Inventario falla y sin marca si responde; un segundo admin no espera a Inventario; un pedido Cancelado ya no se entrega ni se devuelve dos veces), el barredor (libera con el motivo `Cancelacion`, no baja la marca si Inventario falla, corta tras tres fallos seguidos) y PostgreSQL real (la restricción, el índice, la lista con tope y orden, y el recorrido completo: cancelar con Inventario caído, marca guardada junto al historial y barredor que la termina cuando vuelve).
- **Prueba con el sistema levantado (12/12, correcta):** procedimiento en [pruebas-de-fallo.md](pruebas-de-fallo.md), 2.17 (se retiene el producto con un bloqueo en la base para que Inventario no responda). Al cancelar, el pedido quedó `Cancelado` con `StockReleasePending` en `t`; al soltar el bloqueo, el barredor del worker bajó la marca a `f` y el stock del producto subió de 29 a 30.

### 4.7 Regresión desde cero con la corrección (12/12/2026)

Con el código de `dev` en `a386b35` (la corrección de la sección 4.6), en un proyecto de Docker aparte: el esquema cambió y una base ya creada no toma la columna nueva. No apareció ningún hallazgo nuevo.

- **Tests:** 832 de 832 (`dotnet test`, 54 s).
- **Arranque:** todo sano en unos 50 s, con 24 productos, 126 categorías y ningún pedido. La base nueva tiene la columna `StockReleasePending` (`boolean`, `false` por defecto), la restricción `ck_order_stockpending` y el índice `ix_order_stockrelease`.
- **Comprobaciones por script:** checklist 36 de 36, colección de Postman 37 de 37, permisos 11 de 11, y contrato OpenAPI e idempotencia OK.
- **Carga del catálogo:** 0,3 s sin límite de red, 1,0 s en 4G y 2,5 s en 4G lento (segunda corrida; la primera, con la máquina todavía ocupada por el checklist, dio 0,4 s, 1,1 s y 2,5 s).
- **Cancelar con Inventario sin responder** (prueba 2.17 de [pruebas-de-fallo.md](pruebas-de-fallo.md), por script): con la fila del producto retenida 45 s, la cancelación respondió 200 en 5,1 s con el pedido `Cancelado`. En la base quedaron `StockReleasePending` en `true`, el cobro `Reembolsado` (un solo registro), la reserva `Confirmada` y el stock sin volver, y marcarlo `Entregado` respondió 409. Al soltar el bloqueo, el barredor del worker liberó el stock enseguida: la marca pasó a `false`, el stock subió de 29 a 30 con un solo movimiento `Cancelacion`, la reserva quedó `Liberada`, el cobro no se devolvió de nuevo y el historial terminó en `Cancelado`, firmado por el admin y con el motivo.

## 5. Nota para demos

La base queda con los productos y pedidos de prueba de la checklist. Antes de una demo conviene otro `docker compose down -v`.
