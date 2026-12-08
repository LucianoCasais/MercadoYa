# MercadoYa — Revisión de secretos

> **Fecha:** 29/11/2026. **Alcance:** archivos versionados, historial completo de git, configuración de Docker Compose, logs de los servicios y almacenamiento del navegador.
> **Documentos relacionados:** [`keycloak.md`](./keycloak.md) · [`componentes-spof-cap.md`](./componentes-spof-cap.md)

## 1. Resumen

Todos los secretos del repositorio son **de desarrollo** y están a la vista a propósito, para que el sistema levante con un solo comando. No se encontró ningún secreto real:

- no hay ningún `.env` versionado, ni ahora ni en el historial;
- no hay claves privadas;
- no aparece ningún token con formato de GitHub, AWS, OpenAI o Slack en el historial completo.

Se encontraron **dos problemas reales** (H1 y H2; H3 a H6 son de gravedad baja): **no exponen nada**, pero hacen que cambiar o faltar un secreto rompa el sistema sin avisar. **H2 se corrigió el 04/12. H1 también se corrigió el 04/12 en el compose y se comprobó contra un broker real ([`pruebas-de-fallo.md`](./pruebas-de-fallo.md), 2.14).**

## 2. Inventario

| Secreto | Valor de desarrollo | Dónde se define | Quién lo usa | Cuándo se aplica |
|---|---|---|---|---|
| Contraseña de PostgreSQL (usuario `mercadoya`) | `mercadoya_dev` | `.env` → `POSTGRES_PASSWORD` (valor por defecto en `docker-compose.yml`) | postgres, keycloak, api, worker y payments | **Solo al crear el volumen** `pgdata` |
| Admin de la consola de Keycloak | `admin` / `admin_dev` | `.env` → `KEYCLOAK_ADMIN_PASSWORD` | Personas (consola) | **Solo en el primer arranque** (usuario *bootstrap*) |
| Usuario de RabbitMQ | `mercadoya` / `mercadoya_dev` | `.env` → `RABBITMQ_PASSWORD` (única fuente; el compose la escribe en las definiciones al arrancar, ver H1) | rabbitmq, api, worker y la consola | En cada arranque del broker |
| Secreto del client `orders-worker` | `dev-only-change-me` | `.env` → `ORDERS_WORKER_SECRET` **y** `infra/keycloak/mercadoya-realm.json`. Con `dotnet run`, `Properties/launchSettings.json` de api y worker | keycloak, worker y api (la api, en los dos modos: cancelación del admin y, en modo Sync, la compra). También la colección de Postman (`workerSecret`) | El realm se importa **solo con la base vacía** |
| Contraseñas de los usuarios de prueba | `Admin123!` y `Cliente123!` | `infra/keycloak/mercadoya-realm.json` | Personas | Importación del realm |
| Claves de firma de los tokens (RSA) | Las genera Keycloak | Base `keycloak` | Keycloak firma; api y payments solo descargan las claves públicas | Al importar el realm |
| Cadenas de conexión para `dotnet run` | `mercadoya_dev` | `appsettings.json` de api, worker y payments | Desarrollo local fuera de Docker | Siempre (en Docker las pisan las variables de entorno) |
| Claves de los tests | Se generan en cada corrida | `ApiHost` y `PaymentsHost` (tests) | Solo los tests | — |

## 3. Lo que está bien

| Práctica | Cómo se comprobó |
|---|---|
| `.env` fuera del repositorio | Está en `.gitignore`. `git log --all` confirma que nunca se versionó un `.env` ni archivos `.pem`, `.pfx`, `.key` o `id_rsa` |
| Historial limpio | Se buscaron en todo el historial tokens con formato conocido (GitHub, AWS, OpenAI, Slack) y claves privadas: ninguno |
| El navegador no tiene secretos | El client `web` es público y usa PKCE. Los tokens quedan en memoria (`keycloak-js`), no en `localStorage`. `localStorage` solo guarda el carrito |
| Contraseñas de usuarios solo en Keycloak | Ninguna tabla de MercadoYa guarda contraseñas: los servicios solo reciben tokens firmados |
| Mínimo privilegio en payments | Solo recibe su cadena de conexión y la configuración para validar tokens. No conoce el secreto del worker ni la contraseña de RabbitMQ |
| Logs sin datos sensibles | Revisados los logs de api, worker, payments, web y keycloak: 0 tokens JWT, 0 `Bearer` y 0 contraseñas de desarrollo |
| Valores por defecto declarados | Cada secreto del compose tiene la forma `${VARIABLE:-valor_dev}`: con el `.env` se cambia sin tocar el compose. RabbitMQ era la excepción hasta que se corrigió H1 |

## 4. Hallazgos

| # | Gravedad | Hallazgo | Recomendación |
|---|---|---|---|
| **H1** | Media · **corregido el 04/12** | **RabbitMQ ignora `RABBITMQ_PASSWORD`.** `definitions.json` declara el usuario `mercadoya` con la contraseña `mercadoya_dev` escrita en el archivo, y esa definición manda sobre la del `.env`. Lo **verificamos con un broker descartable** arrancado con `RABBITMQ_DEFAULT_PASS=otra-clave` y las mismas definiciones: `otra-clave` es rechazada y `mercadoya_dev` es aceptada. Si alguien cambia la contraseña solo en el `.env`, la api y el worker usan la nueva y el broker los rechaza | **Corrección:** hay una sola fuente. No alcanza con quitar el usuario de `definitions.json` y confiar en `RABBITMQ_DEFAULT_PASS`: un nodo nuevo que importa definiciones al arrancar **no crea el usuario por defecto** (documentación de RabbitMQ). Por eso `definitions.json` pasó a ser una plantilla con `@@RABBITMQ_PASSWORD@@` y el `entrypoint` del servicio `rabbitmq` en `docker-compose.yml` reemplaza ese texto por `RABBITMQ_PASSWORD` y escribe `/etc/rabbitmq/definitions.json`, que es lo que lee `rabbitmq.conf`. Si la contraseña está vacía o tiene caracteres fuera de `A-Z a-z 0-9 . _ ~ + = @ % -`, el contenedor se detiene con un mensaje claro, en lugar de generar un JSON roto. **Comprobado el 04/12 contra un broker real** (pruebas-de-fallo 2.14): con `RABBITMQ_PASSWORD` distinta de la de desarrollo, la consola acepta la nueva y rechaza `mercadoya_dev`, api y worker se conectan y una compra se confirma; con una contraseña inválida el contenedor no arranca y lo avisa |
| **H2** | Media · **corregido el 04/12** | **Secreto de desarrollo escrito en el código.** `ServiceTokenProvider.cs` usaba `kc["ClientSecret"] ?? "dev-only-change-me"`. Si en otro entorno faltaba la configuración, el worker no fallaba al arrancar: usaba en silencio el secreto de desarrollo y fallaba recién al pedir el primer token | **Hecho:** el código ya no trae secreto. `ServiceTokenOptions.From` lanza `InvalidOperationException("Falta Keycloak:ClientSecret…")` al registrar los servicios, así que la api y el worker no arrancan sin él; lo mismo si falta la URL de Keycloak. El valor de desarrollo para `dotnet run` quedó solo en los perfiles de `Properties/launchSettings.json` de la api y del worker (el del worker es nuevo). Ese archivo no se publica, así que tampoco entra en la imagen de Docker. En Docker el secreto llega por `Keycloak__ClientSecret`. Además, `ToString()` de las opciones muestra `ClientSecret = ***`. Tests: `ServiceTokenProviderTests` (sin secreto o con el secreto en blanco, la api y el worker no arrancan) |
| H3 | Baja · **documentado el 08/12** | **Cambiar `POSTGRES_PASSWORD` o `KEYCLOAK_ADMIN_PASSWORD` con los datos ya creados no tiene efecto en el servidor.** Solo se aplican al crear el volumen o en el primer arranque. Los servicios sí toman la contraseña nueva, así que no pueden conectarse a la base | **Hecho:** `.env.example` lo avisa junto a las dos variables. Para cambiarlas: `docker compose down -v` (borra los datos) o cambiarlas también en el servidor (`ALTER USER`, consola de Keycloak) |
| H4 | Baja · **ya no aplica (04/12)** | ~~La api recibe el secreto del worker aunque no lo use.~~ Al 29/11 solo lo usaba en modo Sync. Hoy lo usa también en modo Async: la cancelación del admin libera el stock (`/internal/v1/stock/**`) y devuelve el cobro por gRPC (`RefundOrder`), las dos con el token de servicio | La api necesita `Keycloak__ClientSecret` en los dos modos: no sacárselo |
| H5 | Baja (solo desarrollo) | Todo viaja por HTTP: Keycloak en `start-dev` con `sslRequired: none`, y los tokens, la API y la consola de RabbitMQ sin cifrar | Para producción: HTTPS en todos los servicios públicos, Keycloak con `start` y certificado, y `sslRequired: external` |
| H6 | Baja (solo desarrollo) | **Valores de desarrollo por defecto en el código.** `RabbitMqOptions.From` (`Messaging.cs`) usa `mercadoya_dev` si falta `RabbitMq:Password`, y los `appsettings.json` de api, worker y payments traen cadenas de conexión con esa misma clave. Es la clave de desarrollo, ya pública en este repositorio, así que no filtra nada; pero en otro entorno que olvide la variable el servicio intentaría conectarse con ella y fallaría recién al conectar | Mismo criterio que H2 para producción: sin valor por defecto y con error al arrancar si falta. **Decisión del equipo:** se deja como endurecimiento previo a producción, no se cambia en esta entrega (hoy los `appsettings.json` y `launchSettings` sirven para `dotnet run` y los tests dependen de ellos; sacarlos sin poder probar toda la suite sería un riesgo mayor que el hallazgo). Queda abierto a propósito en la lista de abajo |

## 5. Antes de compartir o desplegar el proyecto

- [ ] Generar valores nuevos y fuertes para las cuatro variables del `.env` y guardarlas en un gestor de secretos, no en el repositorio.
- [ ] Cambiar el secreto del client `orders-worker` en el realm y en el `.env`. La contraseña de RabbitMQ ya sale solo de `RABBITMQ_PASSWORD` (H1 corregido).
- [ ] Sacar del realm los usuarios de prueba, o cambiarles la contraseña.
- [ ] Hacer el reinicio desde cero (`docker compose down -v`) para que tomen efecto las contraseñas de PostgreSQL y del admin de Keycloak (H3).
- [x] Corregir H2 para que un secreto faltante falle al arrancar (hecho el 04/12).
- [ ] Activar HTTPS (H5).
- [ ] Quitar los valores por defecto de desarrollo del código y de los `appsettings.json` (H6; abierto a propósito, ver la decisión en la tabla).
- [ ] Rotar las claves de firma de Keycloak: *Realm settings → Keys*.
- [ ] Volver a correr `python tests/e2e/verificar_permisos.py` y la checklist E2E con los secretos nuevos.
