# MercadoYa — ER de pedidos (esquema `pedidos`)

> **Estado:** implementado. La fuente de verdad es [`infra/postgres/init/02-mercadoya-schema.sql`](../infra/postgres/init/02-mercadoya-schema.sql) (no hay migraciones: un cambio de esquema exige `docker compose down -v`).
> **Documentos relacionados:** [`catalogo-er.md`](./catalogo-er.md) · [`secuencia-checkout-saga.md`](./secuencia-checkout-saga.md) · [`arquitectura-general.md`](./arquitectura-general.md)

## 1. Diagrama

```mermaid
erDiagram
    Order ||--|{ OrderItem : "tiene lineas"
    Order ||--|{ OrderStatusHistory : "registra cambios"
    Order {
        uuid Id PK
        varchar UserId "sub de Keycloak"
        varchar Status "Pendiente, Confirmado, Rechazado, Entregado, Cancelado"
        varchar Reason "solo si Rechazado"
        bigint TotalCents "mayor que 0"
        varchar DeliveryMethod "Retiro o Envio"
        varchar DeliveryAddress "solo con Envio"
        varchar ContactPhone
        varchar ContactEmail
        varchar IdempotencyKey "unico por usuario"
    }
    OrderItem {
        uuid OrderId PK
        int ProductId PK "sin FK: es de otro modulo"
        varchar ProductName "congelado"
        bigint UnitPriceCents "congelado, mayor que 0"
        int Quantity "de 1 a 99"
    }
    OrderStatusHistory {
        bigint Id PK
        uuid OrderId FK
        varchar FromStatus
        varchar ToStatus
        varchar ActorType "Cliente, Admin o Sistema"
        varchar Note "motivo de la cancelacion"
    }
```

`OrderItem.ProductId` no tiene clave foránea porque el producto vive en el esquema `catalogo` (otro módulo): el pedido guarda el nombre y el precio congelados y nunca consulta esas tablas.

## 2. Restricciones que protege la base

La API valida primero y responde 400 con un mensaje por campo; la tabla es la última barrera si alguien escribe por SQL o desde otro servicio. Un test por cada regla comprueba que la tabla rechaza lo mismo que la API (`OrderTableRulesTests`, `OrderDeliveryStoreTests`, `OrderHistoryStoreTests`).

| Regla | Dónde | Por qué |
|---|---|---|
| `TotalCents > 0` | `Order` | Cada línea cuesta más de 0 y tiene al menos 1 unidad: un pedido por $ 0 solo puede ser un error |
| `Order.TotalCents` = suma de `UnitPriceCents × Quantity` de sus líneas | API (`CheckoutService`), no la base | Lo calcula la API al crear el pedido con los precios que congela en las líneas (`order.Items.Sum(...)`) y es el importe que se cobra y se devuelve en Pagos. La base solo exige `TotalCents > 0`: comprobar que el total coincide con la suma de otra tabla pide un trigger, y hoy los pedidos solo se crean por el checkout. Lo controla `CheckoutServiceTests` (por ejemplo `480000 × 2 + 520000`) |
| `Quantity BETWEEN 1 AND 99` | `OrderItem` | 99 es el máximo por producto de `CheckoutService.MaxQuantityPerLine`; un test inserta ese valor y el siguiente para que API y tabla no se separen |
| `UnitPriceCents > 0` | `OrderItem` | El precio congelado nunca es 0 |
| Estado y motivo coherentes | `Order` | `Reason` existe si y solo si el pedido está `Rechazado` |
| Entrega y contacto | `Order` | Forma de entrega `Retiro`/`Envio`, dirección solo con `Envio`, teléfono de 8 a 15 dígitos y email con forma `a@b.c` |
| `UNIQUE (UserId, IdempotencyKey)` | `Order` | Un doble clic o un reintento no crea dos pedidos |
| Cancelar exige motivo | `OrderStatusHistory` | `Note` obligatoria (3 a 200 caracteres) cuando `ToStatus = 'Cancelado'` |

### Cómo cuenta la API los textos (igual que PostgreSQL)

PostgreSQL cuenta **caracteres** (`char_length`, `varchar(n)`); .NET `string.Length` cuenta unidades UTF-16, y un emoji ocupa 2. Si la API midiera con `.Length`, un motivo de `🙂🙂` (2 caracteres) pasaría el mínimo de 3, la base lo rechazaría y la API respondería 500. Por eso todos los largos de texto del módulo usan `PgText.Length` (en `MercadoYa.Shared`), que cuenta caracteres, y `PgText.Truncate` nunca corta un emoji a la mitad.

| Texto | Regla | Observaciones |
|---|---|---|
| Motivo (`note`) al cancelar o entregar | 3 a 200 caracteres **si se manda**; obligatorio solo al cancelar | El CHECK de `Note` vale para cualquier cambio, no solo cancelar: `ok` al entregar también se rechaza (400) |
| Dirección de envío | 5 a 200 caracteres | Se admiten saltos de línea y tabulaciones |
| Teléfono / email | máximos de 30 / 150 caracteres, más forma | |
| Cualquier texto | sin `U+0000` ni otros caracteres de control (salvo tab y salto de línea) ni unidades UTF-16 sueltas | PostgreSQL no guarda NUL ni UTF-8 inválido: sin esta regla sería un 500 al guardar |
| Nombres (token, actor, comprador) | se limpian y se recortan a 150 caracteres con valor por defecto | No se rechazan: vienen del token, no del formulario |

`TextParityStoreTests` comprueba contra la base real la propiedad que importa: **todo texto que la API acepta, la tabla también lo guarda** (emojis, espacios Unicode, NUL, controles, unidades sueltas). Que la API sea más estricta que la tabla no es un error; lo contrario sí.

### Orden de los efectos al cambiar el estado desde el admin

Cancelar toca tres cosas: el pedido, el cobro (devolución) y el stock. La devolución del cobro **no se puede deshacer**, así que se hace **después** de que la base aceptó el cambio:

1. Se valida el estado y el motivo (400 si algo no cumple; no se toca nada).
2. Se abre la transacción y se bloquea el pedido (`SELECT … FOR UPDATE`).
3. Se escribe el cambio en la transacción **sin confirmarla** (`SaveAsync`): acá disparan los CHECK de la tabla.
4. Recién entonces se devuelve el cobro y se libera el stock.
5. Se confirma la transacción.

Si la base rechaza el paso 3, no se devolvió nada. Si la devolución falla (Pagos caído), la transacción se descarta y el pedido sigue Confirmado: se puede reintentar y es idempotente. Riesgo residual: que falle el `COMMIT` mismo después de devolver el cobro (una caída de la base justo en ese instante, no una regla de datos); el reintento de la cancelación lo deja consistente.

## 3. Índices: qué consulta usa cada uno

Cada índice existe porque lo usa una consulta real (cada índice extra encarece cada alta de pedido y cada cambio de estado). PostgreSQL **no** indexa solo las claves foráneas, así que también se indica qué pasa con cada una.

| Consulta | Índice | Notas |
|---|---|---|
| Listado del panel de admin sin filtro: `ORDER BY CreatedAt DESC, Id` paginado | `ix_order_createdat` (`CreatedAt DESC, Id`) | Devuelve las filas ya ordenadas: la página 1 lee solo las primeras N entradas del índice en vez de ordenar todos los pedidos. El `Id` desempata para que la paginación sea estable |
| Listado del panel filtrado por estado: `WHERE Status = … ORDER BY CreatedAt DESC, Id` | `ix_order_status` (`Status, CreatedAt DESC, Id`) | Mismo criterio, con el estado como prefijo. También sirve al conteo por estado |
| Barredor del worker: pedidos `Pendiente` sin publicar hace un rato (`ORDER BY PublishedAt`, `FOR UPDATE SKIP LOCKED`) | `ix_order_pending` (`PublishedAt WHERE Status = 'Pendiente'`) | Índice parcial: solo contiene los pedidos en curso, que son pocos aunque haya millones de pedidos resueltos |
| Repetición de un pedido: `WHERE UserId = … AND IdempotencyKey = …` | Índice de `UNIQUE (UserId, IdempotencyKey)` | El mismo índice que garantiza la unicidad sirve para la búsqueda |
| Ver un pedido: `WHERE Id = … AND UserId = …` | Clave primaria `Id` | Filtra por `Id` y después comprueba el dueño |
| Líneas de un pedido (`Include(Items)`) | Clave primaria de `OrderItem` (`OrderId, ProductId`) | Su prefijo `OrderId` es el índice de la clave foránea |
| Historial de un pedido: `WHERE OrderId = … ORDER BY Id` | `ix_orderhistory_order` (`OrderId, Id`) | También es el índice de la clave foránea `OrderId` |
| Pedidos de un usuario | Sin índice | No existe ninguna consulta que los liste. Se quitó `ix_order_user` porque nadie lo usaba: solo hacía más lenta cada escritura. Si se agrega "mis pedidos", va junto con el índice que lo sirva |

### Cómo comprobar que se usan

Con la base levantada (en PowerShell, la consulta entra por stdin):

```powershell
"EXPLAIN SELECT * FROM pedidos.\"Order\" ORDER BY \"CreatedAt\" DESC, \"Id\" LIMIT 20;" | docker compose exec -T postgres psql -U mercadoya -d mercadoya
```

Con pocos pedidos PostgreSQL prefiere recorrer la tabla entera porque es más barata que el índice; el índice rinde cuando la tabla crece. Para ver que el plan *puede* usarlo se puede anteponer `SET enable_seqscan = off;` en la misma sesión. Los tiempos medidos se registran en [`verificacion.md`](./verificacion.md) cuando se corren.
