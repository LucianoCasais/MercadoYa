# MercadoYa

Sistema de gestión y catálogo web de ventas (.NET 10 + Angular + Keycloak). Diseño en `docs/`; verificación de los indicadores del acta en [`docs/verificacion.md`](docs/verificacion.md) y pruebas de caída en [`docs/pruebas-de-fallo.md`](docs/pruebas-de-fallo.md).

Bocetos de pantallas (HTML interactivo): [`docs/boceto-pantallas.html`](docs/boceto-pantallas.html)

## Documentación

| Documento | Contenido |
|---|---|
| [`docs/arquitectura-general.md`](docs/arquitectura-general.md) | Componentes, conexiones, seguridad y fallos |
| [`docs/secuencia-checkout-saga.md`](docs/secuencia-checkout-saga.md) | SAGA del checkout: pasos, compensaciones y diagramas de secuencia |
| [`docs/consistencia-eventual.md`](docs/consistencia-eventual.md) | Qué es consistente, la zona de consistencia eventual y sus garantías |
| [`docs/mensajeria.md`](docs/mensajeria.md) | RabbitMQ: topología, mensaje, reintentos y cola de mensajes muertos |
| [`docs/base-de-datos.md`](docs/base-de-datos.md) | Bases, esquemas y dueños, scripts de creación y convención de nombres (con ejemplos de SQL a mano) |
| [`docs/catalogo-er.md`](docs/catalogo-er.md) | ER del esquema `catalogo`: tablas, restricciones, índices y cómo cambia el stock |
| [`docs/pedidos-er.md`](docs/pedidos-er.md) | ER del esquema `pedidos`: tablas, restricciones, y qué consulta usa cada índice |
| [`docs/grpc-pagos.md`](docs/grpc-pagos.md) | Cobro y devolución por gRPC (worker y api → payments): contrato, resiliencia, seguridad e idempotencia |
| [`docs/contratos.md`](docs/contratos.md) | Contratos entre módulos: gRPC de pagos, mensaje de la cola, endpoints internos de stock y OpenAPI; cómo se versionan |
| [`docs/keycloak.md`](docs/keycloak.md) | Keycloak: realm, clients, flujos de login y de servicio, validación del token y tareas comunes |
| [`docs/componentes-spof-cap.md`](docs/componentes-spof-cap.md) | Tabla de componentes del despliegue, puntos únicos de falla (probados) y análisis CAP |
| [`docs/revision-secretos.md`](docs/revision-secretos.md) | Inventario de secretos, buenas prácticas verificadas, hallazgos y lista para producción |
| [`docs/pruebas-de-fallo.md`](docs/pruebas-de-fallo.md) | Pruebas automáticas y manuales de caídas y concurrencia |
| [`docs/verificacion.md`](docs/verificacion.md) | Verificación de los indicadores del acta |
| [`docs/manual-de-usuario.md`](docs/manual-de-usuario.md) | Guía de uso para clientes y administradores |
| [`docs/alcance-y-justificacion.md`](docs/alcance-y-justificacion.md) | Alcance del acta, lo que se agregó y por qué, riesgos y exclusiones |

## Arranque

### Requisitos

| Qué | Para qué |
|---|---|
| **Docker Desktop** (Windows o macOS) o Docker Engine, con **Docker Compose 2.20 o posterior** (`docker compose version`) | Levantar todo el sistema. Es lo único obligatorio |
| ~1 GB de RAM libre para los contenedores y ~5 GB de disco | Medido el 29/11: los 8 contenedores usan 0,8 GB (Keycloak, 460 MB). El disco es para las imágenes y la caché de build |
| Puertos libres: 3000, 5001, 5003, 5432, 5672, 8081 y 15672 | Web, API, gRPC de pagos, PostgreSQL, RabbitMQ, Keycloak y consola de RabbitMQ |
| Opcional: .NET 10 SDK, Node 22 o superior y Python 3 | Tests (`dotnet test`), correr la web o la API fuera de Docker y los scripts de `tests/e2e/` |

### Levantar el sistema

```bash
git clone https://github.com/LucianoCasais/MercadoYa.git
cd MercadoYa
cp .env.example .env           # en PowerShell: Copy-Item .env.example .env
docker compose up -d --build   # infraestructura + api, payments, 2 réplicas del worker y web
docker compose ps              # esperar a que todo figure healthy (Keycloak es el más lento)
```

- **Primera vez:** tarda unos minutos, porque descarga las imágenes y compila .NET y Angular.
- **Las siguientes:** alrededor de un minuto (medido: entre 41 y 63 s).
- **`.env`:** es opcional; si no existe, se usan los mismos valores de desarrollo.

Al terminar, la tienda queda en http://localhost:3000. Para entrar, los usuarios de prueba son `cliente@mercadoya.local` / `Cliente123!` (compra) y `admin@mercadoya.local` / `Admin123!` (panel de administración).

| Servicio | URL | Acceso de desarrollo |
|---|---|---|
| Web (Angular + nginx) | http://localhost:3000 | Usuarios de prueba (arriba) |
| API (Swagger) | http://localhost:5001/swagger | Token de Keycloak |
| Keycloak (consola) | http://localhost:8081 | `admin` / `admin_dev` |
| RabbitMQ (consola) | http://localhost:15672 | `mercadoya` / `mercadoya_dev` |
| PostgreSQL | `localhost:5432` | `mercadoya` / `mercadoya_dev` |
| Payments (gRPC) | `localhost:5003` | Token de servicio de `orders-worker` |

Con Docker Compose el checkout es asíncrono por defecto: la API publica el pedido en RabbitMQ y el worker ejecuta la SAGA. Si se corre la API con `dotnet run`, el valor de `appsettings.json` es `Sync`; para el modo asíncrono hay que definir `Checkout__Mode=Async` (y tener RabbitMQ y el worker).

### Modo de respaldo: comprar sin RabbitMQ ni worker

Si RabbitMQ o el worker fallan, la API puede procesar la compra dentro de la misma request: reserva el stock, cobra y confirma sin usar la cola. Desde la raíz del repo, en PowerShell:

```powershell
$env:CHECKOUT_MODE = "Sync"       # en bash: export CHECKOUT_MODE=Sync
docker compose up -d payments web
```

Con eso se levantan PostgreSQL, Keycloak, Payments, la API y la web; el worker no. Si RabbitMQ no logra arrancar, Docker avisa `optional dependency "rabbitmq" failed to start` y sigue con lo demás: tarda segundos si RabbitMQ se cierra con un error, y hasta unos 2 minutos si queda colgado. Para volver al modo normal: `Remove-Item Env:CHECKOUT_MODE` (en bash, `unset CHECKOUT_MODE`) y `docker compose up -d`. La prueba completa está en [`docs/pruebas-de-fallo.md`](docs/pruebas-de-fallo.md), 2.16.

### Comprobar que anda

```bash
docker compose ps                                  # postgres, keycloak, rabbitmq, api y payments en (healthy); worker y web en Up
curl http://localhost:5001/health/ready            # {"status":"Healthy", ...}
python tests/e2e/checklist_e2e.py                  # 36 comprobaciones de punta a punta (deja datos de prueba)
python tests/e2e/verificar_permisos.py             # 401/403 en todos los endpoints de admin (no modifica datos)
```

### Comandos útiles

| Comando | Qué hace |
|---|---|
| `docker compose logs -f api worker payments` | Logs en vivo (JSON por evento; se puede buscar por `CorrelationId`) |
| `docker compose stop` / `docker compose start` | Detener y volver a arrancar, conservando los datos |
| `docker compose up -d --build web` | Reconstruir un solo servicio después de cambiar su código |
| `docker compose down` | Borrar los contenedores; **los datos se conservan** (volúmenes) |
| `docker compose down -v` y después `docker compose up -d --build` | **Reinicio desde cero:** borra los datos y vuelve a crear la base, el realm y la topología. Conviene hacerlo antes de una demo |

### Problemas frecuentes

| Síntoma | Solución |
|---|---|
| `failed to connect to the docker API` | Docker Desktop no está abierto: abrirlo y esperar a que diga *Engine running* |
| `port is already allocated` | Otro programa usa ese puerto: cerrarlo. Si es el de PostgreSQL (5432), RabbitMQ (5672, 15672) o Payments (5003), también se puede cambiar el lado izquierdo del `ports:` en `docker-compose.yml`. Los de la web, la API y Keycloak (3000, 5001 y 8081) están fijos en la configuración de la web y del realm |
| `dependency failed to start: container mercadoya-rabbitmq-1 is unhealthy` | RabbitMQ no arrancó, y tampoco el worker, que lo necesita. El catálogo y el panel andan; la causa está en `docker compose logs rabbitmq`. Mientras tanto se puede vender con el modo de respaldo (arriba) |
| `Additional property required is not allowed` | La versión de Docker Compose es anterior a la 2.20: actualizar Docker Desktop |
| `docker compose ps` muestra `starting` un rato | Normal en Keycloak (tarda unos 40 s): la api y el worker esperan a que esté listo |
| La web muestra una versión vieja | `docker compose up -d --build web` y recargar sin caché (Ctrl+F5) |
| Cambios en `infra/` (SQL, realm, colas) que no se aplican | Solo se aplican con los volúmenes vacíos: reinicio desde cero |
| Errores 401 o de login | Ver [`docs/keycloak.md`](docs/keycloak.md), sección *Problemas frecuentes* |

### Desarrollar con `dotnet run`

Para correr la API, Payments o el worker desde el IDE no tienen que estar levantados los contenedores de esos servicios: ocupan los puertos 5001 y 5003, y un worker en contenedor consumiría los pedidos de la cola en lugar del que se está depurando. Levantar solo la infraestructura:

```bash
docker compose up -d postgres keycloak rabbitmq
```

Si el sistema completo ya estaba levantado: `docker compose stop api payments worker web`.

La api y el worker toman el secreto del client `orders-worker` del perfil de `Properties/launchSettings.json`, que `dotnet run` usa por defecto. El código no trae un valor por defecto: sin `Keycloak:ClientSecret` no arrancan (por ejemplo, con `--no-launch-profile`).

Usuarios de prueba del realm `mercadoya`: `admin@mercadoya.local` / `Admin123!` (rol `admin`) y `cliente@mercadoya.local` / `Cliente123!` (rol `cliente`). Los clientes que se registren por su cuenta reciben el rol `cliente`.

Para reiniciar todo desde cero (scripts SQL, realm y topología se aplican solo en el primer arranque): `docker compose down -v` y después `docker compose up -d --build`.

### Documentación de la API (Swagger)

La especificación OpenAPI se publica en http://localhost:5001/swagger (JSON en `/swagger/v1/swagger.json`). Cada endpoint tiene resumen, respuestas posibles (incluidos `401`, `403` y `503` donde corresponde) y su tag: Catálogo, Pedidos, Admin - Productos, Admin - Pedidos e Interno - Stock. `POST /api/v1/orders` muestra el header obligatorio `Idempotency-Key`. Los endpoints protegidos llevan un candado e indican qué rol necesitan.

Para probarlos desde Swagger hace falta un token: el realm no habilita el flujo con contraseña, así que se obtiene con *Get New Access Token* de Postman, igual que en las carpetas de cliente y admin de la colección (usuarios de prueba de arriba) y se pega en **Authorize** (solo el token, sin la palabra `Bearer`). Para una revisión rápida de la documentación no hace falta token: `Authorize` solo es necesario para ejecutar endpoints protegidos.

El contrato versionado en git vive en `contracts/openapi-v1.json`. Se regenera con el sistema levantado y también sirve para detectar cambios no documentados:

```bash
python tests/e2e/exportar_openapi.py            # escribe contracts/openapi-v1.json
python tests/e2e/exportar_openapi.py --check    # sale con código 1 si el archivo no coincide con la API
```

### Probar la API con Postman

Importar [`docs/postman/MercadoYa.postman_collection.json`](docs/postman/MercadoYa.postman_collection.json) y el entorno [`docs/postman/MercadoYa.local.postman_environment.json`](docs/postman/MercadoYa.local.postman_environment.json). Las carpetas se corren en orden (salud, catálogo, 401, cliente, admin y worker) y cada request valida su código HTTP. Las de cliente y admin piden el token desde la pestaña Authorization de la carpeta (*Get New Access Token*, con los usuarios de prueba de arriba).

Postman y Swagger se complementan: Swagger documenta el contrato (qué recibe y devuelve cada endpoint) y Postman es el cliente que ejecuta las pruebas. `contracts/openapi-v1.json` se puede importar en Postman (*Import > File*) para generar una colección con todos los endpoints.

## Base de datos

Los scripts de `infra/postgres/init/` se ejecutan en orden al crear el volumen:

| Script | Contenido |
|---|---|
| `01-databases.sql` | BD `payments` (propia del servicio de pagos) y `keycloak` |
| `02-mercadoya-schema.sql` | Esquemas `catalogo` (Category jerárquica con `ParentId`, Product, StockMovement, StockReservation) y `pedidos` (Order, OrderItem, OrderStatusHistory: quién cambió cada estado, cuándo y por qué) |
| `03-seed.sql` | Árbol del menú (6 categorías, 24 subcategorías, 96 hojas) y 24 productos con stock inicial |
| `04-payments-schema.sql` | `PaymentRecord` con `OrderId` único |

Importes en centavos. `Stock >= 0` está garantizado por un `CHECK`, y la unicidad de `(UserId, IdempotencyKey)`, `(OrderId, ProductId)` de la reserva y `OrderId` del pago sostiene la idempotencia. **El SQL es la fuente de verdad del esquema**; los `DbContext` lo mapean sin migraciones.

## Keycloak (`infra/keycloak/mercadoya-realm.json`)

Detalle de los flujos, la validación del token y las tareas comunes en [`docs/keycloak.md`](docs/keycloak.md).

| Elemento | Configuración |
|---|---|
| Realm | `mercadoya`, auto-registro habilitado, email como usuario |
| Roles | `admin` y `cliente` (rol por defecto: `cliente`) |
| Client `web` | Público, Authorization Code + PKCE (S256), redirect `http://localhost:3000/*` (y `http://localhost:4200/*` para `ng serve`) |
| Client `orders-worker` | Confidencial, client credentials (secret de desarrollo en el realm) |
| Audience | Mapper que agrega `mercadoya-api` al token de ambos clients |
| Issuer | Fijo en `http://localhost:8081/realms/mercadoya` (`KC_HOSTNAME`); los servicios descubren las claves por `http://keycloak:8080` |

## RabbitMQ (`infra/rabbitmq/definitions.json`)

Exchange `orders` → cola `orders` (quorum, `x-delivery-limit` 5) con DLX `orders.dlx` → cola `orders.dead`. Routing key `order.requested`. El archivo es una plantilla: la contraseña del usuario `mercadoya` sale de `RABBITMQ_PASSWORD` (`.env`) y el compose la escribe al arrancar el broker. Todos los servicios del compose tienen `restart: unless-stopped`.

## Módulos

| Proyecto | Responsabilidad | Estado |
|---|---|---|
| `MercadoYa.Shared` | Roles, políticas, contratos del mensaje y validación JWT con Keycloak | Listo |
| `Modules/Catalogo` | Productos y árbol de categorías; listado con búsqueda, paginación y detalle públicos (sin filtro por categoría: el acta lo deja fuera) | Listo: lectura con caché en memoria (header `X-Cache: HIT/MISS`, se invalida con el ABM y con cada cambio de stock; TTL 60 s) y ABM admin (`/api/v1/admin/products`, baja lógica) |
| `Modules/Inventario` | Reserva atómica e idempotente, confirmación y liberación, endpoints internos de stock, ajuste del admin (`PATCH /api/v1/admin/products/{id}/stock`) e historial de stock con quién hizo cada movimiento (`GET /api/v1/admin/products/{id}/stock/history`) | Listo |
| `Modules/Pedidos` | Entidades, máquina de estados, checkout (Sync y Async con RabbitMQ), pedidos del cliente y del admin, SAGA con compensación y resiliencia con Polly | Listo |
| `MercadoYa.Api` | Host REST versionado (`/api/v1`, header `api-supported-versions`), Swagger, CORS, errores en ProblemDetails y health checks (`/health/live`, `/health/ready` en JSON) | Listo |
| `MercadoYa.Worker` | Consumidor de la cola `orders` que ejecuta la SAGA (reservar stock, cobrar, confirmar o compensar) y dos barredores: uno que vuelve a publicar los que siguen Pendiente a los 2 min (a los 15 vencen) y otro que libera el stock de las cancelaciones que quedaron pendientes; 2 réplicas en Docker | Listo |
| `MercadoYa.Payments` | Servicio gRPC de cobro simulado y devolución, idempotentes, con BD propia; solo acepta el token de servicio de `orders-worker` (client credentials) | Listo. gRPC en `localhost:5003` (local y Docker); health checks en `localhost:5004` con `dotnet run` (en Docker, solo dentro del contenedor). Rechaza importes con `amount_cents % 1000 == 999` (por ejemplo un producto de $ 9,99) |
| `tests/MercadoYa.Tests` | xUnit: dominio, checkout, SAGA, resiliencia, API y seguridad; con PostgreSQL y RabbitMQ reales (Testcontainers) | Listo (832 tests, todos correctos, medidos el 12/12; cobertura de 96,6 % sin el código generado, medida el 08/12) |

Contratos en `contracts/` (`payments.proto`, `order-requested.json` y `openapi-v1.json`, este último generado con el script de la sección Swagger).

## Tests

```bash
dotnet test                                        # todos (los de integración levantan PostgreSQL y RabbitMQ descartables: requiere Docker)
dotnet test --filter "Category!=Integracion"       # solo los que no necesitan Docker
```

## Pendiente

- Cambiar los secretos de desarrollo antes de compartir o desplegar el proyecto: lista en [`docs/revision-secretos.md`](docs/revision-secretos.md), sección 5.
