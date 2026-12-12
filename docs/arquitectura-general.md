# MercadoYa — Diagrama general de arquitectura

> **Estado:** implementado (revisado el 08/12/2026). Nació como propuesta de diseño (borrador v2, alineada con el Acta de Constitución: entrega antes del 14/12/2026, máximo 80 h; el alcance y sus recortes están en [`alcance-y-justificacion.md`](./alcance-y-justificacion.md)); el 29/11 se corrigió lo que cambió en la implementación (migraciones, mega menú y healthchecks), y el 08/12 se sumó lo que agregaron las correcciones de la devolución (devolución del cobro al cancelar, reenvío y vencimiento de los pedidos Pendiente) y por qué no hay más piezas (sección 2.1).
> **Cambios v2:** categorías jerárquicas y filtro por `categoryId` (el filtro se quitó el 04/12: el acta deja fuera los filtros por categoría); `payments` valida JWT contra Keycloak (conexión 12), registro de clientes, seguimiento del pedido por enlace, mapeo de roles/audience y regla del issuer en Docker.
> **Documentos relacionados:** [`secuencia-checkout-saga.md`](./secuencia-checkout-saga.md) · [`catalogo-er.md`](./catalogo-er.md) · [`grpc-pagos.md`](./grpc-pagos.md) · [`keycloak.md`](./keycloak.md) · carpeta `contracts/` (contratos congelados el día 1).

## 1. Diagrama

![Diagrama general de arquitectura de MercadoYa](./arquitectura-general.svg)

**Cómo leerlo**

- Línea continua: llamada funcional (HTTP, gRPC, mensaje o acceso a datos).
- Línea punteada: interacción de seguridad con Keycloak (validación de JWT y token de servicio).
- Camino del checkout: `web` → `api` → RabbitMQ → `worker` → (stock en `api`, cobro en `payments`) → estado final en la BD de pedidos.
- Camino de la cancelación, que solo hace el administrador: `web` → `api` → devolución del cobro en `payments` → pedido Cancelado, con quién lo canceló y por qué → liberación del stock en la misma `api`. Si Inventario no responde, el pedido queda Cancelado con el stock pendiente y el `worker` lo libera cuando vuelve.

**Cómo editarlo:** el diagrama es un SVG (`arquitectura-general.svg`) y se puede abrir en cualquier navegador, editor de texto o herramienta vectorial (Inkscape, Figma, draw.io).

## 2. Estilo arquitectónico

**Monolito modular más dos piezas satélite.**

- `api` es un monolito modular: tres módulos (Catálogo, Inventario y Pedidos) con fronteras claras dentro de un mismo despliegue.
- `worker` y `payments` se separan porque aportan valor técnico concreto: mensajería asíncrona y comunicación gRPC con base de datos propia.
- Se evita deliberadamente una arquitectura de microservicios completa: el equipo es de 2 personas y el plazo es corto (entrega antes del 14/12/2026).

### 2.1 Qué no se agregó y por qué

El acta no nombra gRPC, RabbitMQ ni la segunda base de datos, y sumarlos ya amplió el esfuerzo técnico (por qué se hizo y cómo se contuvo el riesgo: [`alcance-y-justificacion.md`](./alcance-y-justificacion.md), secciones 2 y 3). Por eso no se agregó ninguna otra pieza que el sistema no necesite:

| Pieza | Por qué no está | Cuándo haría falta |
|---|---|---|
| **API Gateway** | El navegador habla con una sola API: el `worker` no tiene endpoints y `payments` solo atiende por gRPC a los servicios. Sería un contenedor más, un salto más en cada request y otro punto único de falla, para hacer lo que la `api` ya hace (rutas versionadas, validación del JWT y CORS) | Con varias APIs públicas |
| **BFF** (un backend por tipo de cliente) | Hay un solo cliente, la web, y la `api` devuelve lo que sus pantallas necesitan. El acta excluye la app móvil | Con una app móvil que necesite otras respuestas |
| **WebSockets (SignalR)** para avisar el estado del pedido | El pedido se resuelve en segundos. La pantalla de seguimiento lo consulta una vez por segundo, hasta 30 veces: es una lectura por clave primaria y funciona igual con varias réplicas de la `api`. Con SignalR harían falta sesiones fijas o un canal compartido entre réplicas | Con procesos largos o muchos usuarios esperando a la vez |
| **Bulkhead** (límite de llamadas simultáneas a cada servicio) | Cada réplica del `worker` procesa un pedido por vez, así que nunca tiene más de una llamada en curso. `payments` ya está aislado: es otro proceso, con otra base | Si el `worker` procesara varios pedidos en paralelo |

## 3. Componentes

| Componente | Tecnología | Puerto | Responsabilidad | Dueño |
|---|---|---|---|---|
| **web** | Angular (standalone, signals) servido con nginx | 3000 | Tienda pública (`/tienda`) y panel de administración (`/admin`, carga diferida). Login, guards por rol, polling del estado del pedido y seguimiento por enlace directo (`/tienda/pedido/:id`) | Ambos (A: catálogo y admin de productos; B: carrito, checkout y admin de pedidos) |
| **api** | .NET 10, REST `/api/v1` | 5001 | Expone el catálogo, el ABM de productos, los pedidos y los endpoints internos de stock. Valida JWT. Publica `OrderRequested`. Cuando el administrador cancela un pedido, devuelve el cobro en `payments` y libera el stock | A (Catálogo e Inventario) y B (Pedidos) |
| **worker** | .NET 10, `BackgroundService` | — | Consume `OrderRequested` y orquesta la SAGA: reserva stock, cobra y confirma, o compensa (libera el stock y devuelve el cobro). También vuelve a publicar los pedidos que siguen Pendiente a los 2 minutos, y los vence a los 15; y libera el stock de las cancelaciones que quedaron pendientes porque Inventario no respondía | B |
| **payments** | .NET 10, gRPC | 5003 | Cobro y devolución simulados, idempotentes por `orderId`. Base de datos propia | A |
| **Keycloak** | Keycloak 26 | 8081 | Servidor de identidad (OIDC / OAuth 2.0): login, auto-registro de clientes, roles `admin` y `cliente`, clients de servicio | A |
| **RabbitMQ** | RabbitMQ 4 | 5672 (AMQP) / 15672 (consola) | Broker: exchange, cola durable `orders`, DLX y cola `.dead` | B |
| **PostgreSQL** | PostgreSQL 16 | 5432 | BD `mercadoya` (esquemas `catalogo` y `pedidos`) y BD `payments` | A y B |

## 4. Módulos internos de la `api`

| Módulo | Esquema | Responsabilidad principal | Dueño |
|---|---|---|---|
| **Catálogo** | `catalogo` | Productos y árbol de categorías (`ParentId`): listado, búsqueda, paginación, detalle y ABM (baja lógica). Sin filtro por categoría: el acta lo deja fuera del catálogo | A |
| **Inventario** | `catalogo` | Stock, movimientos (`StockMovement`) y reservas (`StockReservation`) con operaciones atómicas e idempotentes | A |
| **Pedidos** | `pedidos` | Creación del pedido con sus datos de entrega, máquina de estados con historial (quién, cuándo y por qué), seguimiento de **un** pedido por quien lo compró (no es un historial: el acta lo excluye) y administración: entregar o cancelar, solo el administrador | B |

Los módulos se comunican por interfaces y por identificadores, nunca consultando las tablas de otro esquema.

## 5. Conexiones entre componentes

| # | Origen → Destino | Protocolo | Autenticación | Propósito |
|---|---|---|---|---|
| 1 | web → Keycloak | HTTPS (OIDC, Authorization Code + PKCE) | Client público `web` | Iniciar sesión y obtener el JWT |
| 2 | web → api | HTTP/REST | `Authorization: Bearer <JWT>` (excepto catálogo público) | Catálogo, pedidos y administración |
| 3 | api → Keycloak | HTTP (JWKS / discovery) | — | Obtener claves para validar firma, issuer y audience |
| 4 | api → PostgreSQL | TCP (EF Core) | Usuario de BD | Persistencia de catálogo, inventario y pedidos |
| 5 | api → RabbitMQ | AMQP (publisher confirms) | Usuario del broker | Publicar `OrderRequested` |
| 6 | RabbitMQ → worker | AMQP (consumo con ack manual, prefetch 10) | Usuario del broker | Entregar pedidos a procesar |
| 7 | worker → Keycloak | HTTP (client credentials) | Client `orders-worker` | Obtener token de servicio |
| 8 | worker → api | HTTP (`/internal/v1/stock/**`) | Bearer del client `orders-worker` (claim `azp`) | Reservar, confirmar y liberar stock |
| 9 | worker → payments | gRPC (`ChargeOrder` y `RefundOrder`) | Bearer del client `orders-worker` | Cobrar el pedido. Devolver el cobro si el pedido vence o si no se supo si se cobró |
| 10 | worker → PostgreSQL | TCP (EF Core) | Usuario de BD | Actualizar el estado del pedido |
| 11 | payments → PostgreSQL | TCP (EF Core) | Usuario de BD | Registrar cada pago (`PaymentRecord`) |
| 12 | payments → Keycloak | HTTP (JWKS / discovery) | — | Obtener claves para validar el Bearer del worker y de la api (firma, issuer, audience y `azp`) |
| 13 | worker → RabbitMQ | AMQP (publisher confirms) | Usuario del broker | Volver a publicar los pedidos que siguen Pendiente |
| 14 | api → payments | gRPC (`RefundOrder`; en modo `Sync`, también `ChargeOrder`) | Bearer del client `orders-worker` | Devolver el cobro cuando el administrador cancela |
| 15 | api → Keycloak | HTTP (client credentials) | Client `orders-worker` | Obtener el token de servicio de las conexiones 14 y 16 |
| 16 | api → api (Pedidos → Inventario) | HTTP (`/internal/v1/stock/**`) | Bearer del client `orders-worker` | Liberar el stock al cancelar; en modo `Sync`, también reservar y confirmar. No está en el diagrama porque no sale de la `api` |

Las llamadas 8, 9 y 14 van protegidas con Polly (timeout, reintentos con backoff y circuit breaker). La 16 no reintenta: la `api` se llama a sí misma dentro de la request del usuario.

El modo `Sync` es el respaldo para comprar sin RabbitMQ ni worker: la `api` hace los pasos de la SAGA dentro de la request ([`pruebas-de-fallo.md`](./pruebas-de-fallo.md), 2.16).

## 6. Seguridad

| Recurso | Acceso |
|---|---|
| `GET /api/v1/products`, `GET /api/v1/categories` | Público |
| `POST /api/v1/orders`, `GET /api/v1/orders/{id}` | Rol `cliente`. El `userId` sale del claim `sub` del token, nunca del cuerpo. Cada cliente ve solo sus pedidos |
| `/api/v1/admin/**`: ABM de productos, ajuste e historial de stock; listado, detalle, historial y cambio de estado de los pedidos | Rol `admin` |
| `/internal/v1/stock/**` | Solo el client de servicio `orders-worker` |
| gRPC `Payments.ChargeOrder` y `Payments.RefundOrder` | Solo el client de servicio `orders-worker` |

- Toda validación de token comprueba **firma, issuer, audience y rol**.
- Las contraseñas solo existen en Keycloak.
- **Registro de clientes:** el realm `mercadoya` habilita el auto-registro (rol `cliente` por defecto). Los usuarios `admin` se crean a mano o por seed del realm.
- **Roles y audience:** Keycloak entrega los roles en `realm_access.roles` y no agrega el audience por sí solo: lo agrega un *mapper* del realm, y los servicios pasan los roles a claims de .NET (`AddKeycloakAuth`, en `MercadoYa.Shared`).
- **Issuer en Docker:** el navegador accede a Keycloak por `localhost:8081` y los servicios por el nombre de red interno. Para que el issuer coincida, `KC_HOSTNAME` lo fija en `http://localhost:8081` y cada servicio valida contra ese valor (`Keycloak:Issuer`), aunque descargue las claves por la red interna (`Keycloak:Authority`). Detalle en [`keycloak.md`](./keycloak.md).
- En Docker, los secretos y las cadenas de conexión llegan por variables de entorno. En el repositorio solo están los valores de desarrollo, a propósito, para que todo se levante con un comando; qué cambiar antes de usarlo fuera de la demostración está en [`revision-secretos.md`](./revision-secretos.md).

## 7. Datos

- **BD `mercadoya`:** esquema `catalogo` (Category, Product, StockMovement, StockReservation) y esquema `pedidos` (Order, OrderItem y OrderStatusHistory, el historial de estados de cada pedido). Cada módulo tiene su propio `DbContext`. No hay migraciones: los scripts de `infra/postgres/init/` son la fuente de verdad del esquema (detalle en [`catalogo-er.md`](./catalogo-er.md)).
- **BD `payments`:** `PaymentRecord` con `OrderId` único. Es propiedad exclusiva del servicio de pagos (*base de datos por servicio*).
- Importes en centavos (`long`).
- **Consistencia:** el stock es consistente (se resuelve con una transacción en la base de datos). El resultado final del pedido es **eventualmente consistente**: entre el `202 Accepted` y el estado final hay una ventana asíncrona. Detalle en [`secuencia-checkout-saga.md`](./secuencia-checkout-saga.md).

## 8. Comportamiento ante fallos y puntos únicos de falla (SPOF)

> Tabla de diseño. El análisis verificado sobre el sistema real (con la evidencia de cada fila), los hallazgos de las pruebas y el análisis CAP están en [`componentes-spof-cap.md`](./componentes-spof-cap.md).

| Si cae… | Sigue funcionando | Se degrada |
|---|---|---|
| **Keycloak** | Catálogo público; tokens vigentes mientras no expiren (las claves de firma quedan en caché) | No hay logins ni registros nuevos ni tokens de servicio nuevos (el worker no puede reservar ni cobrar y los pedidos pasan a `StockNoDisponible`) |
| **RabbitMQ** | Catálogo y panel de administración | Crear pedidos responde 503 (pedido rechazado por `BrokerNoDisponible`). Los mensajes ya encolados se conservan (cola durable). Para vender sin el broker está el modo de respaldo `Sync` |
| **payments** | Catálogo, administración y aceptación de pedidos (202) | Tras agotar reintentos o abrir el circuit breaker, los pedidos terminan Rechazados (`PagoNoDisponible`) y el stock se libera |
| **worker** | Catálogo y administración | Los pedidos quedan Pendiente en la cola. Cuando el worker vuelve los procesa, salvo los que pasaron los 15 minutos: esos vencen (Rechazado, `Vencido`), sin cobro ni stock retenido |
| **api** | Solo los archivos estáticos de `web` | Todo lo demás. Es *stateless*, por lo que se mitiga con réplicas |
| **PostgreSQL** | Solo las páginas del catálogo que estaban en caché (hasta 60 s) | Todo lo demás, incluido el login: Keycloak guarda sus datos en el mismo PostgreSQL. Es un SPOF aceptado para la demostración local (en producción se mitigaría con réplica y respaldos) |

## 9. Escalabilidad

- **api:** sin estado; escala horizontalmente con réplicas detrás de un balanceador. La caché de catálogo vive en memoria de cada réplica, por eso usa un TTL corto (30–60 s) además de la invalidación al editar.
- **worker:** escala con réplicas como **consumidores competidores** sobre la misma cola. La idempotencia por `orderId` evita procesar dos veces.
- **payments:** sin estado; escala con réplicas gracias a la idempotencia por `orderId`.
- **PostgreSQL:** escala vertical en el alcance de este proyecto.

## 10. Observabilidad

- Health checks: `/health/live` y `/health/ready` en `api` y `payments`; healthchecks de Docker en postgres, keycloak, rabbitmq, api y payments (worker y web no tienen).
- Logs estructurados con Serilog.
- `X-Correlation-Id` viaja de punta a punta: HTTP → header del mensaje de RabbitMQ → metadata gRPC.

## 11. Despliegue local

Todo se levanta con Docker Compose:

```bash
docker compose up -d --build
```

| Servicio | URL |
|---|---|
| Tienda y panel admin | <http://localhost:3000> |
| API (Swagger) | <http://localhost:5001/swagger> |
| Keycloak | <http://localhost:8081> |
| Consola de RabbitMQ | <http://localhost:15672> |

Las URLs y puertos son los acordados en `contracts/`; si cambian allí, se actualizan aquí.

## 12. Relación con los temas de la cursada

| Elemento del diagrama | Tema |
|---|---|
| REST `/api/v1`, ProblemDetails, caché | REST robusto, versionado, caché (Prog. IV, clase 12) |
| Keycloak, JWT, client credentials | Autenticación y autorización, OAuth 2.0 (Prog. IV, clases 13 y 15) |
| RabbitMQ y worker | Comunicación asíncrona, desacoplamiento, resiliencia (clases 16 a 18) |
| `payments` por gRPC | RPC y gRPC (clase 11) |
| Polly | Circuit Breaker y Retry (clase 21) |
| SAGA del worker | Transacciones distribuidas, patrón SAGA (clase 22) |
| Docker Compose y healthchecks | Contenerización y observabilidad (clases 10 y 23) |
| Monolito modular + satélites | Monolito modularizado vs microservicios (clases 20 y 21) |
| Tabla de fallos y SPOF | Fallos parciales, SPOF, escalabilidad y CAP (clases 3 y 9) |
