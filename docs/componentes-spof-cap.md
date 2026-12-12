# MercadoYa — Componentes, SPOF y CAP

> **Estado:** relevado sobre el sistema real el 29/11/2026, con `docker compose up -d --build`, y puesto al día el 08/12 (reinicio automático, vencimiento de los pedidos y modo de respaldo). Cada fila de la sección 2 tiene su evidencia: un test, la checklist E2E o una prueba de caída hecha a mano.
> **Documentos relacionados:** [`arquitectura-general.md`](./arquitectura-general.md) (diseño) · [`pruebas-de-fallo.md`](./pruebas-de-fallo.md) · [`consistencia-eventual.md`](./consistencia-eventual.md) · [`keycloak.md`](./keycloak.md) · [`revision-secretos.md`](./revision-secretos.md)

## 1. Tabla de componentes

| Componente | Imagen / tecnología | Puerto (host → contenedor) | Réplicas | Healthcheck | Arranca después de | Estado que guarda | RAM medida | Dueño |
|---|---|---|---|---|---|---|---|---|
| **web** | Angular 22 compilado y servido por `nginx:1.27-alpine` (gzip) | 3000 → 80 | 1 | No | api iniciada | Ninguno: el carrito vive en el navegador | 9 MB | Ambos |
| **api** | .NET 10 (`aspnet:10.0`), REST `/api/v1` | 5001 → 8080 | 1 | `/health/ready` (base de datos) | postgres y keycloak *healthy*; también rabbitmq, pero si no arranca la api levanta igual | Ninguno; caché del catálogo en memoria (60 s) | 50 MB | A y B |
| **worker** | .NET 10, `BackgroundService` | — | **2** | No | api, payments, postgres y rabbitmq *healthy* | Ninguno; token de servicio en memoria | 19 MB cada una | B |
| **payments** | .NET 10, gRPC sobre HTTP/2 | 5003 → 8081 (health en 8080, solo interno) | 1 | `/health/ready` (su base y la preparación al arrancar) | postgres y keycloak *healthy* | Ninguno: sus datos están en la base `payments` | 36 MB | A |
| **keycloak** | `quay.io/keycloak/keycloak:26.0`, `start-dev` | 8081 → 8080 (health en 9000, interno) | 1 | `/health/ready` | postgres *healthy* | Usuarios, sesiones y claves, en la base `keycloak` | 464 MB | A |
| **rabbitmq** | `rabbitmq:4-management` | 5672 (AMQP) y 15672 (consola) | 1 | `rabbitmq-diagnostics ping` | — | Colas quorum `orders` y `orders.dead` (volumen `rabbitdata`) | 158 MB | B |
| **postgres** | `postgres:16` | 5432 | 1 | `pg_isready` | — | Bases `mercadoya`, `payments` y `keycloak` (volumen `pgdata`) | 58 MB | Ambos |

En total, 8 contenedores que usan 0,8 GB de RAM. El orden de arranque es el siguiente:

1. postgres y rabbitmq.
2. keycloak.
3. api y payments.
4. worker.
5. web, que arranca cuando la api ya está iniciada.

**Política de reinicio.** Hasta el 29/11 ningún servicio tenía `restart`: después de reabrir Docker Desktop, los 8 contenedores estaban `Exited` y el sistema seguía detenido hasta que alguien corría `docker compose up -d`. El 04/12 se agregó `restart: unless-stopped` a los 7 servicios del compose: si un contenedor se cae, o si se reinicia Docker, vuelve solo; un `docker compose stop` manual sí lo deja detenido (es lo que usan las pruebas de este documento). Comprobado el 04/12 terminando el proceso de la api con `kill 1` dentro del contenedor (volvió sola y `RestartCount` dio 1); `docker kill` no sirve para esto porque Docker lo toma como parada manual. El reinicio de Docker Desktop también se comprobó: volvieron solos los 8 contenedores ([`pruebas-de-fallo.md`](./pruebas-de-fallo.md), 2.13). Aviso: si otro proyecto de Docker arranca a la vez y ocupa un puerto, el contenedor que lo necesite no vuelve (nos pasó una vez con `payments`). Un servicio que falla al arrancar (por ejemplo, sin su secreto) queda reiniciándose en bucle: se ve en `docker compose ps` y la causa en `docker compose logs <servicio>`.

## 2. Análisis de puntos únicos de falla (SPOF)

Un componente es un SPOF si, al caerse, deja sin funcionar algo que el usuario necesita y no hay otra copia que lo reemplace. Cada caso se probó deteniendo el contenedor con `docker compose stop <servicio>` mientras el resto seguía funcionando.

| Si cae… | ¿SPOF? | Sigue funcionando | Deja de funcionar | Al volver | Evidencia |
|---|---|---|---|---|---|
| **postgres** | **Sí, el mayor:** guarda las tres bases, incluida la de Keycloak | Las páginas del catálogo que ya estaban en la caché (hasta 60 s, `X-Cache: HIT` en 5 ms), `/health/live` y los archivos de la web | Lo demás: el catálogo sin caché, el panel y las compras respondían **500** en la prueba del 29/11 (una compra tardó 6,7 s); desde la corrección responden **503** con `Retry-After`, `/health/ready` da 503 y no se puede iniciar sesión | La api se reconecta sola, sin reiniciarla. **Pero el primer token de servicio falló:** Keycloak usó una conexión ya cerrada y ese pedido quedó `Rechazado (StockNoDisponible)`. Desde la siguiente compra, normal. Desde el 04/12 el pedido de token se reintenta (hallazgo 2) | Prueba del 29/11 |
| **keycloak** | **Sí**, para iniciar sesión y para los tokens de servicio | Catálogo, web y `/health/ready` (200). Quien ya tenía sesión sigue usando la tienda y el panel hasta que vence su token (5 min, más 30 s de tolerancia): la api valida con las claves que ya tiene en caché | No hay logins nuevos. Si la réplica del worker no tiene un token de servicio en caché, no puede reservar: el pedido queda `Rechazado (StockNoDisponible)`. No se cobra y no se pierde stock | El login y los tokens vuelven cuando Keycloak está *healthy* (unos 20 a 40 s después de arrancar) | Prueba del 29/11 |
| **rabbitmq** | **Sí**, para comprar (modo Async) | Catálogo, panel y `/health/ready` (200, a propósito: no lo necesitan) | Crear pedidos: **503**, y el pedido queda `Rechazado (BrokerNoDisponible)`. Los mensajes que ya estaban en la cola se conservan (cola quorum persistente). Para vender sin el broker está el modo de respaldo `Sync` | Una compra se confirma otra vez | Checklist E2E 12 a 14 · `pruebas-de-fallo.md` 2.1 y 2.16 |
| **api** | **Sí** (una réplica) | Los archivos de la web: la tienda muestra el error con "Reintentar" | Todo lo demás. El worker no puede reservar: después de los reintentos y del circuit breaker, el pedido queda `Rechazado (StockNoDisponible)` | Sin estado: se puede reiniciar o replicar sin perder nada | `pruebas-de-fallo.md` 2.4 · prueba en el navegador del 26/11 |
| **payments** | **Sí**, para cobrar (una réplica) | Todo menos el cobro | Los pedidos quedan `Rechazado (PagoNoDisponible)` y el stock vuelve. El circuit breaker evita esperar el timeout en cada pedido | Después de 30 s (breaker semiabierto), se vuelve a cobrar | Checklist E2E 11 · `pruebas-de-fallo.md` 2.2 |
| **worker** | **No** (dos réplicas) | Si cae una réplica, la otra procesa todo | Si caen las dos, los pedidos quedan `Pendiente` en la cola. **No se pierden** | Se procesan apenas vuelve un worker. Los que pasaron los 15 minutos vencen: `Rechazado (Vencido)`, sin cobro ni stock retenido. El stock de una cancelación que quedó pendiente se libera cuando vuelve un worker | `pruebas-de-fallo.md` 2.3, 2.6 y 2.9 |
| **web** | Sí, para la tienda (una réplica) | La API completa (Swagger, Postman) | La tienda y el panel en el navegador | Sin estado | — |
| **La máquina (Docker)** | **Sí**: todo corre en un solo host | — | Todo | Los 8 contenedores vuelven solos cuando arranca Docker (`restart: unless-stopped`, desde el 04/12). Si se habían detenido a mano, `docker compose up -d` | `pruebas-de-fallo.md` 2.13 |

### Hallazgos de las pruebas del 29/11

1. **Con PostgreSQL caído, la api respondía 500 genérico y no 503. (Corregido)** Las compras y el panel devolvían `An error occurred while processing your request.` Ahora un manejador de excepciones (`DatabaseUnavailableHandler`) detecta que la base no responde (conexión rechazada, timeout o apagado del servidor) y contesta **503** con un mensaje claro y `Retry-After: 5`, como ya hace payments (`UNAVAILABLE`). Los errores de SQL o de datos siguen siendo 500. **Verificado el 29/11** con PostgreSQL caído (`docker compose stop postgres`): la web mostró "No pudimos acceder a la base de datos. Probá de nuevo en unos minutos." al confirmar una compra, y `dotnet test` pasó con los cambios.
2. **El primer pedido después de que vuelve PostgreSQL se rechazaba. (Corregido el 04/12)** Keycloak usó una conexión cerrada, el pedido de token del worker falló con 400 y el worker no lo reintentó, porque un 4xx se considera definitivo. Ahora `ServiceTokenProvider` repite el pedido de token hasta 3 veces (esperas de 200 y 500 ms) cuando el problema es pasajero:
   - sin respuesta: red caída, conexión rechazada o más de 3 s sin contestar;
   - 5xx, 408 o 429;
   - una falla interna de Keycloak al autenticar el client: `400 unauthorized_client` con la descripción "Unexpected error when authenticating client". Es lo que pasó el 29/11. El código es el mismo que el de un client mal configurado, así que lo que se mira es la descripción;
   - otro 400 que no trae uno de los errores OAuth que dependen del client (`invalid_client`, `unauthorized_client`, `invalid_grant`, `invalid_request`, `invalid_scope`, `unsupported_grant_type`).

   Un secreto incorrecto (Keycloak responde 401 `unauthorized_client` "Invalid client or Invalid client credentials") no se reintenta: falla enseguida y el log dice que hay que revisar `Keycloak:ClientSecret`. Si se agotan los 3 intentos, lanza un error 503, que en el worker Polly vuelve a reintentar como cualquier falla transitoria.

   **Reproducido el 04/12.** Keycloak va a su base solo cuando el client no está en su caché, y su healthcheck (cada 10 s) descarta las conexiones cerradas. Por eso la falla aparece solo si el token se pide en los primeros segundos después de que vuelve PostgreSQL. Con la caché de Keycloak vacía y PostgreSQL reiniciado, el primer pedido de token recibió `400 unauthorized_client` "Unexpected error when authenticating client" (`500 unknown_error` si lo que falla es la búsqueda del realm) y el siguiente, 200. Con la app:
   - **antes de esta corrección** el worker no reintentó, el pedido quedó `Rechazado (StockNoDisponible)` y el log pedía revisar el secreto (la primera versión del reintento trataba `unauthorized_client` como definitivo);
   - **con la corrección**, el worker reintentó a los 200 ms y el pedido se confirmó, 10,6 s después de que volvió PostgreSQL.

   Los tests de `ServiceTokenProviderTests` usan esas respuestas reales de Keycloak. La otra mitigación posible (que Keycloak valide las conexiones del pool) no hizo falta.
3. **Sin `restart: unless-stopped`.** *Resuelto el 04/12 en el compose y comprobado con la caída del proceso de la api y con el reinicio de Docker Desktop (2.13).* Antes, una caída o un reinicio de Docker dejaba el sistema detenido hasta que alguien lo levantara.

Después de cada prueba el sistema quedó consistente:

- colas `orders` y `orders.dead` en 0;
- ningún pedido trabado en `Pendiente`;
- todas las reservas de los pedidos rechazados en `Liberada`.

## 3. Análisis CAP

El teorema CAP dice que, ante una **partición** (dos partes del sistema que no se pueden comunicar), hay que elegir entre **consistencia (C)**, responder solo con datos correctos y actuales, y **disponibilidad (A)**, responder siempre, aunque sea con datos viejos.

En MercadoYa cada base es un solo nodo, así que no hay particiones entre réplicas de datos. Las "particiones" que importan son las de un servicio que no llega a otro: la api a la base, la api al broker, el worker a payments, cualquiera a Keycloak. La decisión se tomó **por tipo de dato**:

| Dato o decisión | Ante una partición elige | Cómo se ve | Costo aceptado | Evidencia |
|---|---|---|---|---|
| **Stock** | **C** | La reserva es un `UPDATE … WHERE Stock >= n` en una transacción y la base nunca acepta stock negativo (`CHECK`). Si no se llega a la base, no se vende | Sin base no hay ventas | Checklist 10: dos compras del último stock, una sola se confirma |
| **Aceptar un pedido** | **C** | Si no se puede publicar en RabbitMQ, la api responde 503 y rechaza el pedido, en lugar de aceptarlo sin que nadie lo procese | El cliente tiene que reintentar más tarde | Checklist 12 |
| **Estado del pedido** | **A** con consistencia eventual | La api acepta el pedido (202, `Pendiente`) sin esperar el stock ni el cobro, y el estado final llega en segundos | El cliente ve `Pendiente` un momento (la web consulta cada 1 s) | [`consistencia-eventual.md`](./consistencia-eventual.md) |
| **Cobro** | **C**, con respuesta rápida | Si payments no responde, el worker no supone un cobro: rechaza el pedido, devuelve el stock y pide la devolución, por si el cobro se aplicó y la respuesta no llegó. El circuit breaker evita esperas largas. Cada cobro es idempotente por pedido | Se pierde la venta, pero nunca se cobra dos veces ni se cobra sin stock | Checklist 11 · `PaymentsGrpcTests` |
| **Catálogo** | **A** | La caché responde aunque la base no esté (prueba del 29/11) | Puede mostrar datos de hasta 60 s atrás. La caché se invalida en cada cambio hecho por la API, así que en la práctica solo queda viejo ante cambios hechos a mano en la base | Prueba del 29/11 · `CatalogCacheTests` |
| **Autenticación** | **A** | La api valida los tokens con las claves de Keycloak que tiene en caché, así que sigue atendiendo aunque Keycloak no esté | Un usuario dado de baja o con el rol quitado sigue entrando hasta que vence su token (5 min y medio como máximo) | Prueba del 29/11 |

**Sin particiones (PACELC):** en funcionamiento normal se elige **latencia** donde el usuario la nota (caché del catálogo, checkout asíncrono con 202) y **consistencia** donde hay dinero o stock en juego (reserva transaccional, cobro idempotente).

## 4. Si fuera producción

Para la demo local los SPOF se aceptan: es una sola máquina y el acta no pide alta disponibilidad. Para producción, cada uno tiene una mitigación conocida:

| SPOF | Mitigación |
|---|---|
| PostgreSQL | Réplica con failover automático (o un servicio administrado) y backups. Keycloak, con su propia base |
| Keycloak | Dos o más nodos en cluster, con base de datos en alta disponibilidad |
| RabbitMQ | Cluster de 3 nodos: las colas ya son quorum, así que se replican sin cambiar código |
| api, payments y web | Réplicas detrás de un balanceador. Son sin estado: la caché por réplica ya tiene TTL corto pensando en esto |
| Reinicio | En el compose ya está `restart: unless-stopped`. En producción, un orquestador (Kubernetes) que use `/health/live` y `/health/ready`, que ya existen |
| Pedido aceptado sin publicar (si la api se cae entre guardar y publicar) | Ya cubierto: el barredor del worker lo republica a los 2 min y el pedido vence a los 15 (ver [secuencia-checkout-saga.md](secuencia-checkout-saga.md#51-pedidos-que-se-quedan-pendiente)). Un patrón *outbox* daría la garantía al instante |
