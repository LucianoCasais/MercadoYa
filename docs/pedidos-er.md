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
        varchar BuyerName "nombre del comprador"
        varchar Status "Pendiente, Confirmado, Rechazado, Entregado, Cancelado"
        varchar Reason "solo si Rechazado"
        bigint TotalCents "mayor que 0"
        varchar DeliveryMethod "Retiro o Envio"
        varchar DeliveryAddress "solo con Envio"
        varchar ContactPhone
        varchar ContactEmail
        varchar IdempotencyKey "unico por usuario"
        timestamptz CreatedAt "alta"
        timestamptz UpdatedAt "ultimo cambio de estado"
        timestamptz PublishedAt "ultima publicacion en la cola"
        boolean StockReleasePending "cancelado con el stock sin liberar"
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
        varchar FromStatus "nulo solo en el alta"
        varchar ToStatus
        varchar Reason "solo si ToStatus es Rechazado"
        varchar ActorType "Cliente, Admin o Sistema"
        varchar ActorName "nombre del token o del componente"
        varchar ActorId "sub de Keycloak; nulo si es el sistema"
        varchar Note "motivo de la cancelacion"
        timestamptz CreatedAt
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
| Stock pendiente solo en un pedido Cancelado | `Order` (`ck_order_stockpending`) | `StockReleasePending` solo puede ser verdadero si el pedido está `Cancelado`: un pedido Confirmado, Entregado o Pendiente nunca tiene "stock por liberar" |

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
4. Recién entonces se devuelve el cobro.
5. Se confirma la transacción, ya con `StockReleasePending = true`, y se suelta el bloqueo del pedido.
6. Después se libera el stock y se baja la marca.

Si la base rechaza el paso 3, no se devolvió nada. Si la devolución falla (Pagos caído), la transacción se descarta y el pedido sigue Confirmado: se puede reintentar y es idempotente.

**Por qué el stock va después del commit.** Después de devolver el cobro no hay vuelta atrás (la plata está devuelta), y dejar el pedido Confirmado permitiría entregarlo con el cobro devuelto. Por eso el pedido se confirma como **Cancelado antes de llamar a Inventario**, con la marca `StockReleasePending = true` en la misma transacción que el estado y el historial. Después se libera el stock y se baja la marca. Si Inventario falla (o el proceso cae después del commit), el pedido queda Cancelado con la marca puesta, y el barredor del worker (`PendingStockReleaseSweeper`, cada 60 s) pide a Inventario que libere el stock (motivo `Cancelacion`, idempotente) y la baja cuando responde. Mientras tanto lo peor que pasa es que el stock queda retenido de más unos minutos; la plata y el estado del pedido ya son los correctos. La marca se puede ver con `SELECT "Id" FROM pedidos."Order" WHERE "StockReleasePending"`. Además el bloqueo del pedido se suelta en el commit, así que un segundo admin ve el estado nuevo (409) sin esperar a Inventario.

Riesgo residual: que el proceso o la base caigan **entre la respuesta de Pagos y el commit** (milisegundos; no incluye la llamada a Inventario, que antes sí estaba en esa ventana). El pedido queda Confirmado con el cobro devuelto y el reintento de la cancelación lo deja consistente (la devolución es idempotente). Cerrarlo del todo exigiría guardar la intención antes de devolver el cobro, con un estado intermedio `Cancelando` y un barredor que la termine (ver [secuencia-checkout-saga.md](secuencia-checkout-saga.md), sección 10).

## 3. Índices: qué consulta usa cada uno

Cada índice existe porque lo usa una consulta real (cada índice extra encarece cada alta de pedido y cada cambio de estado). PostgreSQL **no** indexa solo las claves foráneas, así que también se indica qué pasa con cada una.

| Consulta | Índice | Notas |
|---|---|---|
| Listado del panel de admin sin filtro: `ORDER BY CreatedAt DESC, Id` paginado | `ix_order_createdat` (`CreatedAt DESC, Id`) | Devuelve las filas ya ordenadas: la página 1 lee solo las primeras N entradas del índice en vez de ordenar todos los pedidos. El `Id` desempata para que la paginación sea estable |
| Listado del panel filtrado por estado: `WHERE Status = … ORDER BY CreatedAt DESC, Id` | `ix_order_status` (`Status, CreatedAt DESC, Id`) | Mismo criterio, con el estado como prefijo. También sirve al conteo por estado |
| Barredor del worker: pedidos `Pendiente` sin publicar hace un rato (`ORDER BY PublishedAt`, `FOR UPDATE SKIP LOCKED`) | `ix_order_pending` (`PublishedAt WHERE Status = 'Pendiente'`) | Índice parcial: solo contiene los pedidos en curso, que son pocos aunque haya millones de pedidos resueltos |
| Barredor del worker: cancelaciones con el stock sin liberar (`WHERE StockReleasePending ORDER BY UpdatedAt`) | `ix_order_stockrelease` (`UpdatedAt WHERE StockReleasePending`) | Índice parcial: casi siempre vacío (solo tiene un pedido mientras Inventario no responde después de una cancelación) |
| Repetición de un pedido: `WHERE UserId = … AND IdempotencyKey = …` | Índice de `UNIQUE (UserId, IdempotencyKey)` | El mismo índice que garantiza la unicidad sirve para la búsqueda |
| Ver un pedido: `WHERE Id = … AND UserId = …` | Clave primaria `Id` | Filtra por `Id` y después comprueba el dueño |
| Líneas de un pedido (`Include(Items)`) | Clave primaria de `OrderItem` (`OrderId, ProductId`) | Su prefijo `OrderId` es el índice de la clave foránea |
| Historial de un pedido: `WHERE OrderId = … ORDER BY Id` | `ix_orderhistory_order` (`OrderId, Id`) | También es el índice de la clave foránea `OrderId` |
| Pedidos de un usuario | Sin índice | No existe ninguna consulta que los liste. Se quitó `ix_order_user` porque nadie lo usaba: solo hacía más lenta cada escritura. Si se agrega "mis pedidos", va junto con el índice que lo sirva |

### Cómo comprobar que se usan

Con la base levantada (en PowerShell, la consulta entra por stdin):

```powershell
'EXPLAIN SELECT * FROM pedidos."Order" ORDER BY "CreatedAt" DESC, "Id" LIMIT 20;' | docker compose exec -T postgres psql -U mercadoya -d mercadoya
```

Con pocos pedidos PostgreSQL prefiere recorrer la tabla entera porque es más barata que el índice; el índice rinde cuando la tabla crece. Para ver que el plan *puede* usarlo se puede anteponer `SET enable_seqscan = off;` en la misma sesión. Los tiempos medidos se registran en [`verificacion.md`](./verificacion.md) cuando se corren.

## 4. Diccionario de datos

Tipos y reglas tal como están en la base (`02-mercadoya-schema.sql`). La API valida lo mismo antes de guardar y responde 400 con un mensaje por campo; la base es la última barrera. Los largos se cuentan en caracteres, como PostgreSQL. PK = clave primaria, FK = clave foránea, UQ = valor único.

### `pedidos.Order`

Pedido de un cliente, con su entrega y su estado.

| Columna | Tipo | Nulo | Reglas en la base | Qué guarda |
|---|---|---|---|---|
| `Id` | uuid | No | PK; lo genera la API al crear el pedido | Identificador; es también el `orderId` del mensaje y del cobro |
| `UserId` | varchar(64) | No | UQ junto con `IdempotencyKey` | Usuario de Keycloak que compra (claim `sub`) |
| `BuyerName` | varchar(150) | No | Por defecto vacío | Nombre del comprador, copiado del token al comprar |
| `Status` | varchar(12) | No | Pendiente, Confirmado, Rechazado, Entregado o Cancelado | Estado actual |
| `Reason` | varchar(20) | Sí | SinStock, StockNoDisponible, PagoFallido, PagoNoDisponible, BrokerNoDisponible o Vencido; si y solo si `Status` = Rechazado | Motivo del rechazo |
| `TotalCents` | bigint | No | > 0 | Total en centavos: suma de precio × cantidad de las líneas (lo calcula la API) |
| `DeliveryMethod` | varchar(10) | No | Retiro o Envio | Forma de entrega |
| `DeliveryAddress` | varchar(200) | Sí | Al menos 5 caracteres; si y solo si `DeliveryMethod` = Envio | Dirección de entrega |
| `ContactPhone` | varchar(30) | No | Dígitos, espacios, guiones, paréntesis y un + inicial; de 8 a 15 dígitos | Teléfono de contacto |
| `ContactEmail` | varchar(150) | No | Forma `algo@dominio.ext` | Email de contacto |
| `IdempotencyKey` | varchar(100) | No | UQ junto con `UserId` | Clave del header `Idempotency-Key`: evita pedidos duplicados por doble clic |
| `CreatedAt` | timestamptz | No | Por defecto `now()` | Alta del pedido |
| `UpdatedAt` | timestamptz | No | Por defecto `now()` | Último cambio de estado |
| `PublishedAt` | timestamptz | No | Por defecto `now()` | Última vez que se publicó en la cola (alta o republicación del barredor) |
| `StockReleasePending` | boolean | No | Por defecto `false`; solo puede ser `true` si `Status` = Cancelado (`ck_order_stockpending`) | El pedido se canceló y el cobro ya se devolvió, pero Inventario no respondió al liberar el stock: el worker lo libera y baja la marca |

### `pedidos.OrderItem`

Líneas del pedido, con nombre y precio congelados al comprar.

| Columna | Tipo | Nulo | Reglas en la base | Qué guarda |
|---|---|---|---|---|
| `OrderId` | uuid | No | PK (con `ProductId`); FK → `Order.Id`, borrado en cascada | Pedido |
| `ProductId` | integer | No | PK (con `OrderId`); referencia a `Product.Id`, sin FK entre módulos | Producto |
| `ProductName` | varchar(150) | No | — | Nombre del producto al comprar |
| `UnitPriceCents` | bigint | No | > 0 | Precio unitario al comprar, en centavos |
| `Quantity` | integer | No | De 1 a 99 | Unidades |

### `pedidos.OrderStatusHistory`

Una fila por cada cambio de estado del pedido, el alta incluida: qué cambió, quién y cuándo.

| Columna | Tipo | Nulo | Reglas en la base | Qué guarda |
|---|---|---|---|---|
| `Id` | bigint | No | PK, la genera la base (identidad) | Identificador; da el orden de escritura |
| `OrderId` | uuid | No | FK → `Order.Id`, borrado en cascada | Pedido |
| `FromStatus` | varchar(12) | Sí | Valores de `Order.Status`; nulo solo en el alta | Estado anterior |
| `ToStatus` | varchar(12) | No | Valores de `Order.Status` | Estado nuevo |
| `Reason` | varchar(20) | Sí | Valores de `Order.Reason`; si y solo si `ToStatus` = Rechazado | Motivo del rechazo |
| `ActorType` | varchar(10) | No | Cliente, Admin o Sistema | Quién hizo el cambio |
| `ActorName` | varchar(150) | No | — | Nombre (del token o del componente) |
| `ActorId` | varchar(100) | Sí | Nulo si y solo si `ActorType` = Sistema | Usuario de Keycloak de la persona |
| `Note` | varchar(200) | Sí | 3 a 200 caracteres; obligatoria si `ToStatus` = Cancelado | Motivo que escribe el admin |
| `CreatedAt` | timestamptz | No | Por defecto `now()` | Cuándo |
