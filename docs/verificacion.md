# Verificación de los indicadores del acta

Evidencia de que el sistema cumple los indicadores del acta. Cada fila dice cómo se comprobó y qué resultó.
El procedimiento de las pruebas de caída está en [pruebas-de-fallo.md](pruebas-de-fallo.md).

**Verificación desde cero — 27/11/2026** (la primera fue el 25/11)

## 1. Indicadores

| Indicador | Cómo se verificó | Resultado |
|---|---|---|
| 100 % de los entregables principales | Checklist E2E (sección 3) | 36 de 36 comprobaciones OK por script (API y base), corrida el 04/12 después de los últimos cambios (reinicio automático de los contenedores, contraseña de RabbitMQ y largos de texto), y los 4 puntos visuales OK en el navegador (sección 3.1) |
| Al menos 20 productos en el catálogo de prueba | Seed de la base al arrancar de cero | 24 productos, 126 categorías |
| Catálogo en menos de 3 s | Carga completa de la página en el navegador (sección 1.1) y `GET /api/v1/products` | Mediana **0,4 s** sin límite de red, **1,0 s** en 4G y **2,6 s** en 4G lento (30/11, ya con las ilustraciones de productos). La API sola: 887 ms recién levantada, 35 ms desde la caché |
| Compra en no más de 5 pasos | Recorrido del checkout en el navegador | 5 pasos o menos, comprobado en el navegador (sección 3.1) |
| 100 % de las funciones admin restringidas al rol admin | `tests/e2e/verificar_permisos.py` contra el sistema levantado (sección 1.2) y `SecurityTests` en `dotnet test` (los 21 endpoints con cada rol) | **11 de 11** endpoints de admin (03/12): 401 sin token o con token falsificado, 403 para cliente y worker, y solo el admin entra. Los 3 internos solo aceptan al worker |
| Cobertura de backend ≥ 40 % | `dotnet test` con coverlet y reportgenerator, sin contar el código generado (04/12) | **95,6 %** de líneas y 91 % de ramas (meta 50 %). Contando el código generado: 76,9 % |
| 0 errores críticos abiertos | Pruebas de fallo y E2E | Ninguno abierto; el único hallazgo (menor) ya está corregido (sección 4) |

### Cobertura por proyecto (04/12/2026, 683 tests)

| Proyecto | Sin código generado | Contando el código generado |
|---|---|---|
| Inventario / Shared | 100 % | 100 % |
| Payments | 99,3 % | 46,4 % |
| Catálogo | 96,6 % | 90,2 % |
| Pedidos | 95,8 % | 75,2 % |
| API | 93,6 % | 93,6 % |
| Worker | 76,1 % | 76,1 % |
| **Total** | **95,6 %** (91 % de ramas) | 76,9 % (72,9 % de ramas) |

El código generado es el que escribe el compilador en `obj/`: las clases de gRPC a partir de `payments.proto` (el servidor en Payments y el cliente en Pedidos) y el regex de las rutas de imagen en Catálogo. No lo escribimos nosotros, así que no tiene sentido medirlo. [`tests/coverage.runsettings`](../tests/coverage.runsettings) deja afuera todo lo que está en `obj/` y lo marcado con `[GeneratedCode]`.

Total: 683 tests, todos correctos (04/12, después de hacer obligatorio el secreto de `orders-worker` y de agregar el reintento del token de Keycloak); la tabla se midió con esos mismos 683. Después, el 04/12, se corrigieron los largos de texto, el orden de la cancelación y el bloqueo del worker, y la suite pasó a **748 tests, todos correctos** (`dotnet test`, 45,7 s); **la cobertura no se volvió a medir con esos 748**, así que la tabla de arriba sigue siendo la de los 683. Para generar el reporte, desde la raíz del repo (`reportgenerator` se instala con `dotnet tool install -g dotnet-reportgenerator-globaltool`):

```bash
dotnet test tests/MercadoYa.Tests --settings tests/coverage.runsettings --collect "XPlat Code Coverage" --results-directory coverage/raw
reportgenerator -reports:"coverage/raw/**/coverage.cobertura.xml" -targetdir:coverage/report -reporttypes:"Html;TextSummary"
```

El reporte queda en `coverage/report/index.html` (la carpeta `coverage/` está en `.gitignore`).

### 1.1 Tiempo de carga del catálogo (26/11/2026)

Se mide lo que ve el usuario: desde que pide `http://localhost:3000/tienda` hasta que el catálogo se ve con productos. Incluye HTML, JS, arranque de Angular, consulta de sesión a Keycloak y respuesta de la API. La web deja la marca `performance.mark('catalogo-visible')` y la muestra en la consola del navegador (`[MercadoYa] Catálogo visible en … ms`). El script abre la página en Edge sin ventana, con la caché vacía y sin sesión, 5 veces por cada red:

```bash
node tests/e2e/medir_carga.mjs
```

| Red (perfiles de DevTools) | Mediana 30/11 (con las 12 ilustraciones de la página) | Mediana 26/11 (sin imágenes) | Antes de las mejoras |
|---|---|---|---|
| Sin límite | 427 ms | 207 ms | 219 ms |
| 4G (9 Mbps, 60 ms) | 1047 ms | 989 ms | 1400 ms |
| 4G lento (1,6 Mbps, 150 ms) | **2568 ms** | 2270 ms | **4896 ms** (no cumplía) |

Cada fila es la mediana de 5 corridas con la caché vacía y sin sesión (valor "medido por la página"). Las ilustraciones y la tipografía Inter suman unos 300 ms en 4G lento, y el objetivo de 3000 ms se sigue cumpliendo con unos 430 ms de margen. Si se agregan más imágenes o más peso a la portada, hay que volver a medir.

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

`docker compose down -v` y `docker compose up -d --build`: todo levantó sano en 63 s (27/11; el 25/11, 53 s), con las 2 réplicas del worker y la web en `http://localhost:3000`. Nació solo:

- Base `mercadoya`: 6 tablas, 24 productos y 126 categorías. Base `payments`: su tabla.
- Keycloak: realm `mercadoya`.
- RabbitMQ: cola `orders` con DLX y `orders.dead`, y 2 consumidores.

## 3. Checklist E2E

Se corrió con un script que inicia sesión igual que la web (Authorization Code + PKCE con redirect a `:3000`) y verifica cada resultado contra la API y la base. Para repetirla, con el sistema levantado (`docker compose up -d --build`):

```bash
python tests/e2e/checklist_e2e.py
```

Solo usa Python 3 sin paquetes extra y tarda unos 2 minutos. Crea productos y pedidos de prueba y detiene unos segundos Payments y RabbitMQ (al terminar los vuelve a levantar). Sale con código 1 si alguna comprobación falla. Última corrida: 04/12/2026, 36 de 36 OK (sobre el sistema reconstruido con `docker compose up -d --build`, con los datos de las corridas anteriores).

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

No quedan hallazgos abiertos.

| Hallazgo | Gravedad | Estado |
|---|---|---|
| La búsqueda no ignoraba las tildes ("cafe" daba 0 resultados) | Menor | Corregido el 26/11: la búsqueda de la tienda y la del panel ignoran mayúsculas y tildes con `translate()` de PostgreSQL, sin cambiar el esquema (`SearchText`, con tests). El punto 13 de la checklist ahora busca "cafe" sin tilde |

## 5. Nota para demos

La base queda con los productos y pedidos de prueba de la checklist. Antes de una demo conviene otro `docker compose down -v`.
