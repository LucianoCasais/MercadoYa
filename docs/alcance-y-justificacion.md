# MercadoYa — Alcance del acta, lo que se agregó y por qué

> **Estado:** revisado el 09/12/2026. Responde al punto 3 de la devolución de la segunda entrega (*alcance y riesgo técnico*, *exclusiones del acta*, *distribución del trabajo*).
> **Documentos relacionados:** [`arquitectura-general.md`](./arquitectura-general.md) · [`mensajeria.md`](./mensajeria.md) · [`grpc-pagos.md`](./grpc-pagos.md) · [`consistencia-eventual.md`](./consistencia-eventual.md) · [`verificacion.md`](./verificacion.md)

## 1. Qué dice el acta y qué tiene el sistema

| Acta de constitución | En el sistema |
|---|---|
| API REST en .NET (productos, categorías, pedidos) con tokens de Keycloak | `api`: tres módulos (Catálogo, Inventario y Pedidos) en un solo despliegue |
| Base de datos con scripts de creación | `infra/postgres/init/`: scripts SQL versionados (sin migraciones) |
| Autenticación y autorización con Keycloak, roles administrador y cliente | Realm `mercadoya` importado al arrancar; permisos por rol en cada endpoint |
| Catálogo web, carrito y checkout con pago simulado | Angular: catálogo, carrito y checkout en 5 pasos; el pago es simulado |
| Panel de administración: productos, stock y pedidos | Angular, ruta `/admin`, solo con rol administrador |
| Documentación básica y código en repositorio | `docs/` y este repositorio |

**Lo que el acta no nombra y el sistema tiene:** un servicio de pagos por gRPC con base propia (`payments`), un consumidor de RabbitMQ (`worker`) y la segunda base de datos. Se sumaron para el checkout, no para el alcance funcional: el cliente ve lo mismo que describe el acta (comprar con pago simulado y que el administrador gestione el pedido). Lo que cambia es el esfuerzo técnico, y así lo reconocemos.

## 2. Por qué se agregaron

El acta pide un "checkout con pago simulado". Un checkout hecho todo dentro de la API funciona, pero no puede probar ni explicar qué pasa cuando un servicio se cae a mitad de una compra, que es justo lo que estudiamos en la carrera (fallos parciales, mensajería asíncrona, RPC, SAGA, consistencia eventual). Por eso el cobro y el procesamiento del pedido se separaron:

- **Pagos aparte, con base propia y gRPC** (parte de Luciano). Pagos ocupa el lugar de la pasarela de pago que el acta deja simulada (sección 4), y una pasarela real es un servicio externo, con sus propios datos y sus propias caídas. Separarlo permite probar esa caída de verdad (`docker compose stop payments`, o su base sin responder) sin tocar el catálogo ni los pedidos: la compra termina `Rechazado (PagoNoDisponible)` y el stock vuelve ([`pruebas-de-fallo.md`](./pruebas-de-fallo.md), 2.2). Su base guarda un registro por pedido (`OrderId` único), así que repetir un cobro o una devolución nunca cobra ni devuelve dos veces. Es gRPC y no REST porque es una llamada entre servicios que el navegador no usa: el cliente y el servidor se generan del mismo contrato (`contracts/payments.proto`), y el código de estado (`UNAVAILABLE`, `DEADLINE_EXCEEDED`…) decide si se reintenta. El modo `Sync` (sección 3) no reemplaza a Pagos: en los dos modos el cobro va por gRPC, y con Pagos caído las compras se rechazan, como pasaría con una pasarela real. Detalle en [`grpc-pagos.md`](./grpc-pagos.md).
- **RabbitMQ y worker** (parte de Diego). La API responde `202` sin esperar el cobro, un pedido no se pierde si el worker está caído (espera en la cola durable) y se pueden agregar réplicas del worker. Si el que está caído es Pagos, el pedido no espera: se rechaza con `PagoNoDisponible`, sin dejar stock ni cobro colgados. Detalle en [`mensajeria.md`](./mensajeria.md) y [`consistencia-eventual.md`](./consistencia-eventual.md).

## 3. Cómo se contuvo el riesgo de la entrega

| Riesgo | Qué se hizo |
|---|---|
| Que la infraestructura impida demostrar el sistema | Todo se levanta con un solo comando (`docker compose up -d --build`), con healthchecks y reinicio automático de los contenedores (`restart: unless-stopped`) |
| Que RabbitMQ o el worker fallen y no haya compra posible | **Modo de respaldo `Sync`:** con `CHECKOUT_MODE=Sync` la API procesa la compra dentro de la misma request, sin RabbitMQ ni worker. Es el mismo código de checkout (lo prueban `CheckoutServiceTests`), y es el valor por defecto de `appsettings.json`. Se levanta con un solo comando, aunque RabbitMQ no arranque ([README](../README.md)). El 08/12 se comprobó así, sin RabbitMQ ni worker: comprar, rechazar un pago, cancelar con devolución y entregar funcionaron igual. La prueba está en [`pruebas-de-fallo.md`](./pruebas-de-fallo.md), 2.16 |
| Que se sigan sumando piezas de infraestructura | No hay API Gateway, BFF ni WebSockets, porque el sistema no los necesita: el motivo de cada uno está en [`arquitectura-general.md`](./arquitectura-general.md), 2.1 |
| Que el sistema se rompa al cambiar algo | 832 tests automáticos, checklist E2E de 36 comprobaciones, verificación de permisos y contrato OpenAPI contra la API real ([`verificacion.md`](./verificacion.md)) |
| Que un fallo no se pueda reproducir o explicar | [`pruebas-de-fallo.md`](./pruebas-de-fallo.md): cada escenario tiene su test y su prueba manual con pasos y resultado |
| Que el alcance siga creciendo | Las exclusiones del acta se respetan (sección 4) y lo agregado después de la devolución es corrección de lo observado, no funciones nuevas |


## 4. Exclusiones del acta

| Exclusión | Qué hace el sistema |
|---|---|
| Historial de pedidos para el cliente | No hay listado de pedidos del cliente. El **seguimiento** es la consulta de **un** pedido por su identificador (`GET /api/v1/orders/{id}`) para ver su estado actual justo después de comprar: la pantalla de seguimiento se abre sola al confirmar la compra y se actualiza hasta que el pedido sale de `Pendiente`. Por eso no hay índice por usuario en `Order` |
| Filtros por categoría en el catálogo | La API pública **no filtra** por categoría (se quitó el parámetro `categoryId`) y la tienda no lo ofrece. El árbol de categorías (raíz › subcategoría › hoja) **sí está en el alcance**: el acta lista "categorías" como parte de la API REST y cada producto debe tener una. Sirve para clasificar los productos, para elegir la categoría al crear o editar un producto en el panel y para mostrar su ruta en la lista de productos del administrador |
| Gestión de envíos con logística externa | El pedido guarda la forma de entrega (`Retiro` o `Envio`), la dirección, el teléfono y el email para que el administrador entregue. No hay costo de envío ni integración con transportistas |
| Notificaciones por email | El email es un dato de contacto. El sistema no envía ningún mensaje |
| Pasarela de pago real | El cobro es simulado: se rechaza el importe que termina en 999 centavos |

## 5. Reparto del trabajo

El listado de módulos del 24/11 asignaba a Luciano cuatro módulos (Catálogo, Inventario, Pagos y Seguridad) y a Diego dos (Pedidos y Procesamiento de pedidos); los módulos de web, base de datos, infraestructura, pruebas y documentación son de los dos. La carga real fue parecida aunque la cantidad de módulos no lo sea: Pedidos y Procesamiento son dos módulos que concentran la lógica de consistencia (SAGA, idempotencia, concurrencia, vencimiento, cancelación con devolución).

| Integrante | Horas del acta | Horas reales | Desvío |
|---|---|---|---|
| Luciano | 40 h | 70 h | +30 h |
| Diego | 40 h | 65 h | +25 h |
| **Total** | **80 h** | **135 h** | **+55 h** |

Además de sus módulos, Luciano dedicó horas a pruebas y revisión: las pruebas desde cero y de caídas, y la revisión de la parte de Diego, que le avisaba los errores para que los corrigiera él. El plazo del 14/12 se respeta; el límite de 80 h no. El desvío estaba previsto en parte: el plan de trabajo del 15/11/2026 estimaba unas 115 h (80 h para lo que pide el acta y 35 h por la profundidad técnica: RabbitMQ, SAGA y gRPC) y lo dejaba registrado como riesgo. Después se sumaron las correcciones de la devolución; el detalle por tarea está en el documento final (sección 11).
