# MercadoYa — Keycloak: login, tokens y permisos

> **Estado:** implementado. Configuración: [`infra/keycloak/mercadoya-realm.json`](../infra/keycloak/mercadoya-realm.json) (se importa al arrancar) y servicio `keycloak` de [`docker-compose.yml`](../docker-compose.yml).
> **Documentos relacionados:** [`arquitectura-general.md`](./arquitectura-general.md) (sección Seguridad) · [`grpc-pagos.md`](./grpc-pagos.md) · [`verificacion.md`](./verificacion.md) (permisos endpoint por endpoint)

## 1. Diagrama

![Keycloak: login, tokens y validación](./keycloak.svg)

## 2. Qué hace Keycloak en MercadoYa

Keycloak es el **servidor de identidad**: guarda los usuarios y sus contraseñas, hace el login y emite los tokens (JWT). La api, payments y el worker **nunca ven una contraseña**: solo reciben y validan tokens firmados por Keycloak.

- **Versión:** Keycloak 26.0, en modo desarrollo (`start-dev`, HTTP).
- **Dónde guarda los datos:** en la base `keycloak` del mismo PostgreSQL.
- **URLs:**
  - Desde el navegador: `http://localhost:8081`.
  - Desde los contenedores: `http://keycloak:8080`.
- **Consola de administración:** <http://localhost:8081>, usuario `admin` / `admin_dev` (variable `KEYCLOAK_ADMIN_PASSWORD`).

## 3. Configuración del realm `mercadoya`

| Elemento | Configuración |
|---|---|
| Login | Con email (el email es el nombre de usuario). Auto-registro habilitado. Sin verificación de email ni recuperación de contraseña (no hay servidor de correo) |
| Roles de realm | `admin` y `cliente`. Rol por defecto: `cliente`, así que quien se registra solo puede comprar |
| Usuarios de prueba | `admin@mercadoya.local` / `Admin123!` (rol `admin`) y `cliente@mercadoya.local` / `Cliente123!` (rol `cliente`). El admin no tiene el rol `cliente`: no puede comprar |
| Tokens | De acceso: duran 5 minutos (`accessTokenLifespan` 300) |
| `sslRequired` | `none`: solo para desarrollo local |
| Idioma | Español: `internationalizationEnabled`, `supportedLocales: ["es"]` y `defaultLocale: "es"`. El login, el registro y los mensajes de error salen en español aunque el navegador pida otro idioma. Al haber un solo idioma, no aparece el selector |

### Clients

| Client | Tipo | Flujo | Para qué |
|---|---|---|---|
| `web` | Público (sin secreto: corre en el navegador) | Authorization Code + PKCE (S256). Redirect y logout solo a `http://localhost:3000/*` y `http://localhost:4200/*` | Login de la tienda y del panel |
| `orders-worker` | Confidencial (con secreto) | Client credentials (cuenta de servicio, sin usuario) | Token de servicio del worker y de la api: reservar, confirmar y liberar stock, cobrar y devolver el cobro |
| `mercadoya-api` | Bearer-only | — | Representa a la API: es el *audience* que llevan los tokens |

Los clients `web` y `orders-worker` tienen un **mapper de audience** que agrega `mercadoya-api` al claim `aud`. Keycloak no lo agrega solo, y sin él la API rechazaría todos los tokens.

## 4. Flujos

### 4.1 Navegador (client `web`, librería `keycloak-js`)

1. **¿Hay sesión?** Al abrir la app, `keycloak-js` consulta la sesión con `check-sso` en un **iframe oculto** (`web/public/silent-check-sso.html`). Así no redirige toda la página a Keycloak y de vuelta. Antes del 26/11 sí lo hacía, y la app se descargaba dos veces.
2. **Ingresar:** "Ingresar", o entrar a una ruta protegida sin sesión, lleva al login de Keycloak con *Authorization Code + PKCE*. Al volver, la app canjea el código por el token y el usuario sigue en la misma pantalla.
3. **Llamar a la API:** el interceptor agrega `Authorization: Bearer <token>` solo a las llamadas a la API. Si al token le quedan menos de 30 s, lo renueva antes (`updateToken(30)`).
4. **Salir:** cierra la sesión en Keycloak y vuelve a `/tienda`.

En la web:

- **Guards:** sin sesión → login de Keycloak; con sesión pero sin el rol → pantalla 403.
- **Respuestas de la API:**
  - Un `401` muestra el aviso "Tu sesión venció" con un botón para volver a ingresar.
  - Un `403` muestra la pantalla 403.

### 4.2 Worker y api (client `orders-worker`)

`ServiceTokenProvider` hace `POST /realms/mercadoya/protocol/openid-connect/token` con `grant_type=client_credentials`, el client id y el secreto. El token trae `azp = orders-worker` y lo guarda en memoria hasta 30 s antes de que venza. Lo usan el worker y la api para:

- `POST /internal/v1/stock/reservations`, `.../confirm` y `.../release` de la api;
- `Payments.ChargeOrder` y `Payments.RefundOrder` por gRPC (ver [`grpc-pagos.md`](./grpc-pagos.md)). La api devuelve el cobro y libera el stock cuando el admin cancela un pedido.

**Configuración.** `Keycloak:ClientSecret` es obligatorio: el código no trae un valor por defecto y, si falta, la api y el worker no arrancan (`Falta Keycloak:ClientSecret…`). Lo mismo si no hay `Keycloak:TokenUrl` ni `Keycloak:Authority`. En Docker el secreto llega por `Keycloak__ClientSecret` (desde `ORDERS_WORKER_SECRET` del `.env`); con `dotnet run`, desde el perfil de `Properties/launchSettings.json` de cada proyecto.

**Reintentos.** Cada pedido de token se corta a los 3 s. Si falla por algo pasajero, se repite hasta 3 veces en total, con esperas de 200 y 500 ms:

- sin respuesta (red, conexión rechazada o timeout);
- 5xx, 408 o 429;
- una falla interna de Keycloak al autenticar el client: `400 unauthorized_client` con la descripción "Unexpected error when authenticating client". Así responde cuando usa una conexión ya cerrada a PostgreSQL (29/11; reproducido el 04/12, ver hallazgo 2 de [`componentes-spof-cap.md`](./componentes-spof-cap.md)). El código es el mismo que el de un client mal configurado: lo distingue la descripción;
- otro 400 sin uno de los errores OAuth que dependen del client.

Un error de configuración (secreto incorrecto: 401 `unauthorized_client`; `invalid_client`, client o realm inexistente…) no se reintenta, y el log dice qué revisar. Si se agotan los intentos, el error sale como 503 y en el worker lo reintenta Polly.

### 4.3 Validación en la api y en payments (`AddKeycloakAuth`, `MercadoYa.Shared`)

| Qué se valida | Valor | Si falla |
|---|---|---|
| Firma | Claves públicas del realm (JWKS), descargadas de la URL interna `Keycloak:Authority` = `http://keycloak:8080/realms/mercadoya` | 401 |
| Emisor (`iss`) | `Keycloak:Issuer` = `http://localhost:8081/realms/mercadoya` | 401 |
| Audiencia (`aud`) | `Keycloak:Audience` = `mercadoya-api` | 401 |
| Vencimiento (`exp`) | 5 minutos desde que se emitió, con 30 s de tolerancia por diferencias de reloj (`ClockSkew`; el valor por defecto de .NET son 5 minutos, que duplicaban la vida del token) | 401 |

Los roles llegan en `realm_access.roles` y se copian a claims de rol de .NET. Después, cada endpoint pide su policy:

| Policy | Exige | Endpoints |
|---|---|---|
| `Admin` | rol `admin` | `/api/v1/admin/**` (productos, stock y pedidos) |
| `Cliente` | rol `cliente` | `POST /api/v1/orders`, `GET /api/v1/orders/{id}` |
| `Worker` | claim `azp = orders-worker` | `/internal/v1/stock/**` y el gRPC de payments |

- **Pedidos:** el `userId` sale del claim `sub` del token, nunca del cuerpo de la request. Un cliente solo ve sus pedidos: el de otro responde 404, no 403, para no revelar que existe.
- **Endpoints públicos:** solo las lecturas del catálogo (`GET /api/v1/products`, `/products/{id}`, `/categories`), los health checks y la documentación (`/swagger`: describe la API, pero llamar a un endpoint protegido sigue pidiendo el token).

**Por qué el issuer está fijo** (`KC_HOSTNAME`): el navegador ve a Keycloak como `localhost:8081` y los contenedores como `keycloak:8080`. Si el issuer dependiera de cómo se llama a Keycloak, un token pedido desde el navegador no coincidiría con lo que esperan los servicios. Por eso:

- Se fija `KC_HOSTNAME=http://localhost:8081` para todos.
- Los servicios igual descargan las claves por la red interna (`KC_HOSTNAME_BACKCHANNEL_DYNAMIC`).

## 5. Tareas comunes

| Tarea | Cómo |
|---|---|
| Entrar a la consola | <http://localhost:8081> → `admin` / `admin_dev` → realm **mercadoya** (selector arriba a la izquierda) |
| Crear otro administrador | Users → *Create user* (email como usuario) → Credentials → *Set password* (sin "Temporary") → Role mapping → *Assign role* → `admin` |
| Ver un token por dentro | Pegarlo en <https://jwt.io> o decodificar la parte del medio (base64). Claims útiles: `sub`, `azp`, `aud`, `realm_access.roles`, `preferred_username`, `email`, `exp` |
| Cambiar el secreto del worker | Cambiarlo en `infra/keycloak/mercadoya-realm.json` (client `orders-worker`) **y** en `ORDERS_WORKER_SECRET` del `.env` (lo leen la api y el worker; con `dotnet run`, en sus `Properties/launchSettings.json`). En Postman, actualizar también la variable `workerSecret` del entorno. Después: `docker compose down -v` y `docker compose up -d --build`, porque el realm solo se importa con la base vacía |
| Cambiar la configuración del realm | Editar `mercadoya-realm.json` y reiniciar desde cero (igual que arriba). Lo que se cambie en la consola se guarda en la base y se pierde con `down -v` |
| Correr la web en otro puerto | Agregar el origen a `redirectUris`, `webOrigins` y `post.logout.redirect.uris` del client `web` |

## 6. Problemas frecuentes

| Síntoma | Causa probable | Solución |
|---|---|---|
| Todo responde 401 al correr la api con `dotnet run` | La api arrancó antes de que Keycloak estuviera listo y no pudo descargar las claves. En Docker no pasa: la api espera a que Keycloak esté *healthy* | Esperar a que `docker compose ps` muestre `keycloak` *healthy* (es el servicio que más tarda) y reiniciar la api |
| `401` con un token que parece bueno | Token vencido (duran 5 minutos) o pedido a otro realm o client sin el audience `mercadoya-api` | Pedir uno nuevo al realm `mercadoya` con el client `web` (usuarios) u `orders-worker` (servicio) |
| "Invalid parameter: redirect_uri" en el login | La web corre en un puerto que el client `web` no tiene registrado | Ver "Correr la web en otro puerto" |
| El worker no puede reservar ni cobrar y los pedidos terminan `StockNoDisponible` o `PagoNoDisponible` | Keycloak caído o secreto del worker distinto del del realm | Revisar `docker compose logs worker`. "Keycloak rechazo el token de servicio… 401 unauthorized_client" es el secreto: que `ORDERS_WORKER_SECRET` coincida con el realm. "Keycloak no entrego el token… en 3 intentos" es Keycloak caído o sin acceso a su base |
| La api o el worker no arrancan: `Falta Keycloak:ClientSecret` | Les falta el secreto: el código no trae uno por defecto | En Docker, revisar `Keycloak__ClientSecret` en `docker-compose.yml`. Con `dotnet run`, no usar `--no-launch-profile` (el perfil de `launchSettings.json` trae el secreto) o pasar la variable `Keycloak__ClientSecret` |
| Cambios del realm que no se aplican | El realm solo se importa la primera vez (con el volumen vacío) | `docker compose down -v` y `docker compose up -d --build` (borra los datos) |
| El login sale en inglés | La base de Keycloak se creó antes del 30/11, cuando el realm no tenía el idioma configurado | `docker compose down -v` y `docker compose up -d --build`. Para no borrar los datos: consola → realm **mercadoya** → *Realm settings* → *Localization* → activar *Internationalization*, dejar solo `es` y elegirlo como idioma por defecto |

## 7. Cómo se verificó

- `SecurityTests` (`dotnet test`) recorre todos los endpoints con cada rol y con tokens inválidos: vencido (hace 1 minuto), de otra audiencia, de otro emisor y con otra firma. `PaymentsGrpcTests` prueba lo mismo en payments.
- Idioma (30/11): con el realm importado en un Keycloak 26.0 limpio, la página de login pedida con `Accept-Language: en-US` responde `lang="es"`, "Inicia sesión en MercadoYa", "Contraseña", "Iniciar sesión" y "Regístrate", y una contraseña incorrecta muestra "Usuario o contraseña incorrectos.".
- `tests/e2e/verificar_permisos.py` hace lo mismo contra el sistema levantado. Lee los endpoints del Swagger y prueba sin token, con token falsificado, como cliente, como worker y como admin. Última corrida, 08/12: 11 de 11 endpoints de admin restringidos. Ver [`verificacion.md`](./verificacion.md), sección 1.2.
