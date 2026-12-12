# MercadoYa — ER del catálogo (esquema `catalogo`)

> **Estado:** implementado. La fuente de verdad es [`infra/postgres/init/02-mercadoya-schema.sql`](../infra/postgres/init/02-mercadoya-schema.sql) (no hay migraciones: un cambio de esquema exige `docker compose down -v`).
> **Documentos relacionados:** [`arquitectura-general.md`](./arquitectura-general.md) · [`consistencia-eventual.md`](./consistencia-eventual.md) · [`verificacion.md`](./verificacion.md)

## 1. Diagrama

![ER del esquema catalogo](./catalogo-er.svg)

**Cómo leerlo**

- **Línea continua:** clave foránea; la base garantiza la relación.
- **Línea punteada:** referencia por id entre módulos, sin clave foránea. Los pedidos viven en otro esquema (`pedidos`) y en otro módulo.
- **Cardinalidad:** va en cada extremo (`1`, `0..1`, `N`). El nombre de la relación va en cursiva, leído desde la tabla referenciada: *Category clasifica Product*.

## 2. Tablas y dueño

| Tabla | Módulo dueño | Qué guarda |
|---|---|---|
| `Category` | Catálogo | Árbol de categorías (raíz › subcategoría › hoja) con `ParentId` y su nivel (`Level` 1 a 3) |
| `Product` | Catálogo | Productos a la venta: precio en centavos, stock actual y baja lógica |
| `StockMovement` | Inventario | Historial de cada cambio de stock, para auditoría: cantidad, motivo, pedido y quién lo hizo (`ActorType`, `ActorId`, `ActorName`) |
| `StockReservation` | Inventario | Stock descontado para un pedido. `Status`: `Reservada` (pedido en curso), `Confirmada` (cobro aprobado: stock vendido) o `Liberada` (el stock volvió) |

Catálogo e Inventario comparten el esquema `catalogo`, pero cada uno tiene su `DbContext` (`CatalogoDbContext` e `InventarioDbContext`). Pedidos nunca consulta estas tablas: pide el stock por la API interna (`/internal/v1/stock/**`) y guarda en sus líneas el nombre y el precio congelados.

### 2.1 Diccionario de datos

Columnas y reglas tal como están en el script. La convención de nombres está en [`base-de-datos.md`](./base-de-datos.md), sección 3.

**`Category`**: árbol de categorías.

| Columna | Tipo | Nulo | Reglas en la base | Qué guarda |
|---|---|---|---|---|
| `Id` | `integer`, identidad | No | Clave primaria; la genera la base | Identificador |
| `Name` | `varchar(80)` | No | Al menos un carácter visible. Único entre hermanas y entre raíces (`ux_category_parent_name`) | Nombre de la categoría |
| `ParentId` | `integer` | Sí | Junto con `ParentLevel`, clave foránea a `(Id, Level)` (`fk_category_parent`, `MATCH FULL`) | Categoría madre; `NULL` en una raíz |
| `Level` | `smallint` | No | De 1 a 3, por defecto 1. Raíz: 1; hija: el nivel de la madre + 1 (`ck_category_level`) | 1 raíz, 2 subcategoría, 3 hoja |
| `ParentLevel` | `smallint` | Sí | Con `ParentId`: los dos o ninguno | Nivel de la madre. Está para que la clave foránea controle el nivel |

**`Product`**: productos a la venta.

| Columna | Tipo | Nulo | Reglas en la base | Qué guarda |
|---|---|---|---|---|
| `Id` | `integer`, identidad | No | Clave primaria; la genera la base | Identificador |
| `Name` | `varchar(150)` | No | Al menos un carácter visible | Nombre del producto |
| `Description` | `varchar(2000)` | No | Por defecto `''` | Descripción; admite saltos de línea |
| `PriceCents` | `bigint` | No | Mayor que 0 | Precio actual, en centavos |
| `Stock` | `integer` | No | Mayor o igual que 0 | Unidades disponibles, ya descontadas las reservadas |
| `CategoryId` | `integer` | No | Clave foránea a `Category.Id` | Categoría (de cualquier nivel) |
| `ImageUrl` | `varchar(500)` | Sí | `http(s)://…` sin espacios, o `/img/productos/<nombre>.<svg\|png\|jpg\|jpeg\|webp>` | Imagen; `NULL` = sin imagen |
| `Active` | `boolean` | No | Por defecto `true` | `false` = baja lógica |

La versión que usa el panel para que dos admins no se pisen (`version` en la API) no es una columna: se calcula con los datos editables de la fila (sección 3).

**`StockMovement`**: historial de stock.

| Columna | Tipo | Nulo | Reglas en la base | Qué guarda |
|---|---|---|---|---|
| `Id` | `bigint`, identidad | No | Clave primaria; la genera la base | Identificador; también da el orden de escritura |
| `ProductId` | `integer` | No | Clave foránea a `Product.Id` | Producto |
| `Delta` | `integer` | No | Distinto de 0 | Cambio de stock: positivo suma, negativo resta |
| `Reason` | `varchar(20)` | No | `Inicial`, `Ajuste`, `Venta`, `Liberacion` o `Cancelacion`. `Ajuste` solo con `ActorType = 'Admin'` | Motivo (sección 4) |
| `OrderId` | `uuid` | Sí | Sin clave foránea: el pedido es de otro módulo | Pedido que causó el movimiento (`Venta`, `Liberacion`, `Cancelacion`) |
| `ActorType` | `varchar(10)` | No | `Admin` o `Sistema` | Quién lo hizo (sección 4.1) |
| `ActorId` | `varchar(64)` | Sí | Obligatorio si y solo si `ActorType = 'Admin'` | `sub` de Keycloak del admin |
| `ActorName` | `varchar(150)` | No | — | Nombre del admin o del componente |
| `CreatedAt` | `timestamptz` | No | Por defecto `now()` | Cuándo ocurrió |

**`StockReservation`**: stock descontado para un pedido.

| Columna | Tipo | Nulo | Reglas en la base | Qué guarda |
|---|---|---|---|---|
| `OrderId` | `uuid` | No | Clave primaria junto con `ProductId`. Sin clave foránea: el pedido es de otro módulo | Pedido |
| `ProductId` | `integer` | No | Clave primaria junto con `OrderId`; clave foránea a `Product.Id` | Producto |
| `Quantity` | `integer` | No | Mayor que 0 | Unidades descontadas |
| `Status` | `varchar(10)` | No | `Reservada`, `Confirmada` o `Liberada` | Estado de la reserva |
| `CreatedAt` | `timestamptz` | No | Por defecto `now()` | Cuándo se reservó |

Transiciones de `StockReservation.Status` (las hace Inventario con sentencias condicionales; detalle en la sección 4):

| De | A | Cuándo |
|---|---|---|
| — | `Reservada` | La SAGA reserva el stock del pedido (el worker, o la API en modo `Sync`) |
| `Reservada` | `Confirmada` | Se aprobó el cobro y el pedido quedó Confirmado: el stock está vendido |
| `Reservada` | `Liberada` | La SAGA compensa: cobro rechazado, Pagos caído o pedido vencido |
| `Confirmada` | `Liberada` | Solo si el admin cancela el pedido (motivo del movimiento: `Cancelacion`). La cancelación libera también una reserva que haya quedado `Reservada` |

`Liberada` es final. La compensación de la SAGA nunca libera una reserva `Confirmada`.

## 3. Decisiones de diseño

| Decisión | Por qué |
|---|---|
| Árbol con `ParentId` (lista de adyacencia) | Es lo más simple para un árbol de 3 niveles. `GET /api/v1/categories` devuelve la lista plana y el cliente arma el árbol. El catálogo no filtra por categoría: el acta lo deja fuera, así que la API tampoco lo ofrece (`?categoryId=` se quitó el 04/12 y hoy se ignora como cualquier parámetro desconocido). El árbol sirve para clasificar cada producto al darlo de alta en el panel |
| `UNIQUE NULLS NOT DISTINCT (ParentId, Name)` | Evita dos categorías hermanas con el mismo nombre, también entre raíces: en un `UNIQUE` común dos `NULL` no chocan y se podrían repetir dos raíces iguales. `NULLS NOT DISTINCT` (PostgreSQL 15+) los trata como iguales |
| Nivel de cada categoría (`Level`, `ParentLevel`) | La clave foránea compuesta `(ParentId, ParentLevel) → (Id, Level)` y el `CHECK Level = ParentLevel + 1` obligan a que cada categoría esté exactamente un nivel debajo de su padre. Así **no puede haber ciclos** (A → B → A, ni una categoría madre de sí misma) ni más de 3 niveles (`CHECK Level BETWEEN 1 AND 3`), sin triggers. `MATCH FULL`: o tiene padre y nivel del padre, o ninguno de los dos |
| Validaciones también en la base | Lo mismo que valida la API (`ProductRules`) lo garantiza la base ante un script u otro servicio: nombre de producto y de categoría con al menos un carácter visible (`CHECK Name ~ '\S'`), descripción de hasta 2000 caracteres (`varchar(2000)`) e imagen `http(s)://…` o `/img/productos/<nombre>.<svg\|png\|jpg\|jpeg\|webp>` (`CHECK` con la misma expresión regular). La API rechaza antes con 400 y un mensaje por campo; la base es la última barrera |
| Importes en centavos (`bigint`) | Sin errores de redondeo: $ 4.800,00 se guarda como 480000 |
| `CHECK (Stock >= 0)` | La base nunca acepta stock negativo, aunque falle la lógica de la API. Respalda la reserva atómica |
| Baja lógica (`Active = false`) | El producto deja de verse en la tienda (el detalle da 404), pero los pedidos que lo incluyen siguen intactos y se puede reactivar |
| Concurrencia optimista con una versión de los datos editables | Si dos admins editan el mismo producto a la vez, el segundo recibe 409 en lugar de pisar el cambio del primero. El panel recibe cada producto con su `version` (una huella del nombre, la descripción, el precio, la categoría, la imagen y si está activo) y la devuelve al guardar; la API la compara con la fila bloqueada (`SELECT … FOR UPDATE`) y guarda en la misma transacción. No incluye el stock: una venta mientras el admin edita no le da 409. Antes se usaba `xmin` (la versión de la fila de PostgreSQL), pero solo cubría los milisegundos entre leer y guardar dentro de la misma request, y el segundo admin pisaba el cambio sin aviso; además `xmin` cambia con cada venta. Sin `version` (un cliente que no la manda) gana la última edición |
| Stock solo con delta | El ajuste del admin suma o resta (`delta`), nunca escribe un valor absoluto: así no pisa ventas que ocurran al mismo tiempo |

## 4. Cómo cambia el stock

Toda operación que toca el stock es **atómica**: ocurre dentro de una sola transacción o de una sola sentencia. Además, siempre deja un `StockMovement`.

| Operación | Quién la dispara | Qué hace en la base | Motivo del movimiento |
|---|---|---|---|
| Alta de producto | Admin (`POST /api/v1/admin/products`) | `INSERT` del producto y del movimiento en la misma transacción (sin movimiento si el stock inicial es 0) | `Inicial` (+stock) |
| Reserva | Worker (`POST /internal/v1/stock/reservations`) | Por cada producto, en orden de id (ver "Orden de los bloqueos"): `UPDATE Product SET Stock = Stock - n WHERE Id = … AND Active AND Stock >= n`. Si algún producto no alcanza, se deshace todo. Si alcanza, inserta una `StockReservation` (`Reservada`) por producto | `Venta` (−n) |
| Confirmación | Worker, cuando se aprueba el cobro y el pedido ya quedó Confirmado (`POST /internal/v1/stock/reservations/{orderId}/confirm`; la SAGA la llama después de confirmar el pedido y, si falla, la repite en la reentrega del mensaje) | Una sola sentencia pasa las reservas de `Reservada` a `Confirmada`. No cambia el stock (ya se descontó al reservar). 404 si el pedido no tiene reserva; 409 si ya se liberó | — |
| Liberación | Worker al compensar, o admin al cancelar | Una sola sentencia pasa las reservas a `Liberada`, bloquea sus productos en orden de id, devuelve el stock solo de esas filas y registra los movimientos. La compensación (`Liberacion`) solo devuelve reservas `Reservada`: nunca deshace una venta confirmada. La cancelación del admin (`Cancelacion`) devuelve también las `Confirmada` | `Liberacion` (+n) si la compensa el worker; `Cancelacion` (+n) si cancela el admin |
| Ajuste | Admin (`PATCH /api/v1/admin/products/{id}/stock`) | `UPDATE … SET Stock = Stock + delta WHERE … AND Stock + delta >= 0`, más el movimiento, en la misma transacción. Si quedaría negativo: 409 | `Ajuste` (±delta) |
| Baja / reactivación | Admin | Solo cambia `Active`: el stock no se toca | — |

- **Idempotencia:**
  - **Reserva:** repetir la del mismo pedido no descuenta dos veces, gracias a la clave primaria `(OrderId, ProductId)` y a la consulta previa. Solo la clave repetida cuenta como "ya reservado": ante cualquier otro error al guardar, la reserva falla y no se cobra un pedido sin stock descontado.
  - **Confirmación:** repetirla responde 200 sin cambiar nada.
  - **Liberación:** repetirla tampoco devuelve el stock dos veces, aunque la cancelación del admin y la compensación del worker lleguen juntas.
  - **Confirmación y liberación a la vez:** gana una de las dos sentencias. O la reserva queda `Confirmada` con el stock vendido, o queda `Liberada` con el stock devuelto una vez, y la confirmación responde 409.
- **Orden de los bloqueos:** la reserva y la liberación toman los productos siempre en orden de id. Si cada una los tomara en un orden distinto, una compra y una cancelación de los mismos productos podrían quedar esperándose entre sí, y PostgreSQL cortaría una de las dos (interbloqueo, error 40P01). La liberación no fijaba el orden hasta el 07/12: lo elegía la base, y al cancelar mientras otros compraban aparecía un 503 ([verificacion.md](verificacion.md), sección 4). Lo cubre `StockConcurrencyTests.Cancelar_y_comprar_a_la_vez_los_mismos_productos_no_se_traba_y_el_stock_cierra`, contra PostgreSQL real.
- **Caché:** cada cambio de stock confirmado invalida la caché del catálogo (`ICatalogChangeNotifier`), así la tienda no muestra stock viejo. La caché vence igual a los 60 s, como red de seguridad.
- **`Cancelacion`:** el endpoint interno de liberación acepta el parámetro opcional `reason` (`Liberacion`, por defecto, o `Cancelacion`; cualquier otro valor da 400). El admin cancela con `Cancelacion` y la compensación de la SAGA usa `Liberacion`, así que el historial distingue un rechazo de una cancelación. Los movimientos anteriores a esta corrección quedaron con `Liberacion`.

### 4.1 Historial de stock: quién hizo cada movimiento

Cada `StockMovement` guarda quién lo hizo:

| Movimiento | `ActorType` | `ActorId` | `ActorName` |
|---|---|---|---|
| `Inicial` del alta de un producto y `Ajuste` | `Admin` | Su usuario de Keycloak (claim `sub`, que no cambia aunque cambie el nombre) | Su nombre, del token (`name`, o nombre y apellido, o el usuario) |
| `Venta`, `Liberacion` y `Cancelacion` | `Sistema` | — | `Procesamiento de pedidos` |
| `Inicial` del seed | `Sistema` | — | `Datos de prueba (seed)` |

- **Los movimientos de un pedido los firma el sistema** porque llegan por los endpoints internos, con el token del worker, aunque la cancelación la haya pedido un admin. Llevan el `OrderId`, y quién canceló el pedido queda en su historial de estados (`pedidos."OrderStatusHistory"`).
- **La base lo garantiza:** `ActorId` existe si y solo si el actor es un admin, y un `Ajuste` solo lo puede hacer un admin (`CHECK`).
- **Endpoint:** `GET /api/v1/admin/products/{id}/stock/history?page=&pageSize=` (rol admin). Devuelve el producto, su stock actual y los movimientos del más nuevo al más viejo, con el **stock que quedó después** de cada uno. Ese stock se calcula hacia atrás desde el stock actual, así las filas más nuevas siempre coinciden con el stock real aunque alguien lo haya cambiado por fuera de la API.
- **Panel:** botón **Historial** en Admin · Productos (y "Ver historial" al editar un producto), en `/admin/productos/{id}/historial`.

## 5. Índices

Cada índice existe porque lo usa una consulta real. PostgreSQL **no** indexa solo las claves foráneas, así que también se indica qué pasa con cada una.

| Consulta | Índice | Notas |
|---|---|---|
| Listado paginado de la tienda y del admin (`ORDER BY Name, Id`) | `ix_product_name` (`Name, Id`) | Recorre en orden y corta en la página: no ordena toda la tabla |
| Búsqueda por nombre sin tildes (`translate(lower(Name), …) LIKE '%texto%'`) | `ix_product_search` (GIN de trigramas, extensión `pg_trgm`) | Es la única forma de indexar un "contiene". La expresión del índice es exactamente la que genera EF desde `SearchText` (un test controla que no se separen) |
| Historial de stock de un producto (`ORDER BY Id DESC`) | `ix_stockmovement_product` (`ProductId, Id DESC`) | También es el índice de la clave foránea `ProductId` |
| Hijas de una categoría y clave foránea `ParentId` | `ux_category_parent_name` (`ParentId, Name`) | El `UNIQUE` de la sección 3 tiene `ParentId` como primera columna, así que sirve para las dos cosas |
| Reservas de un pedido | Clave primaria de `StockReservation` (`OrderId, ProductId`) | Se buscan siempre por pedido |
| Clave foránea `StockReservation.ProductId` | Sin índice propio | Solo se usaría al borrar un producto, y los productos nunca se borran (baja lógica) |
| Clave foránea `Product.CategoryId` | Sin índice propio | Ninguna consulta busca productos por categoría (sin filtro por categoría, ver sección 3) y las categorías no se borran |

`ix_product_name_lower`, que existía antes, se sacó: la búsqueda es por "contiene" y nunca lo usaba. `ix_product_category` (`CategoryId WHERE Active`) se sacó el 04/12 junto con el filtro `?categoryId=`, que era la única consulta que lo usaba.

**Evidencia (03/12/2026).** Con 24 productos PostgreSQL recorre la tabla entera, porque es más barato. Para medir con volumen se cargaron 50.000 productos en una base descartable y se corrieron las consultas que genera la API, sin forzar el plan:

| Consulta | Plan que eligió PostgreSQL | Tiempo |
|---|---|---|
| Total de la búsqueda "yerba" (501 resultados) | Bitmap Index Scan sobre `ix_product_search` | 4,3 ms (sin índices: 362 ms) |
| Página de la búsqueda | Index Scan sobre `ix_product_name` | 8,3 ms |
| Página 2 del listado | Index Scan sobre `ix_product_name` | 0,07 ms |

Después de una carga masiva, el índice GIN rinde recién cuando `VACUUM` incorpora las filas nuevas (antes quedan en su lista de pendientes). En funcionamiento normal lo hace solo el autovacuum de PostgreSQL.

## 6. Consultas útiles

```sql
-- Historial de stock de un producto
SELECT "CreatedAt", "Delta", "Reason", "OrderId", "ActorType", "ActorName"
FROM catalogo."StockMovement" WHERE "ProductId" = 1 ORDER BY "Id" DESC;

-- Reservas de un pedido y si se devolvieron
SELECT "ProductId", "Quantity", "Status" FROM catalogo."StockReservation" WHERE "OrderId" = '<id del pedido>';

-- Árbol de categorías (raíz › subcategoría › hoja)
SELECT r."Name" AS raiz, s."Name" AS subcategoria, h."Name" AS hoja
FROM catalogo."Category" r
JOIN catalogo."Category" s ON s."ParentId" = r."Id"
JOIN catalogo."Category" h ON h."ParentId" = s."Id"
WHERE r."ParentId" IS NULL ORDER BY 1, 2, 3;
```

Para conectarse: `docker compose exec postgres psql -U mercadoya -d mercadoya`.

## 7. Imágenes de producto

Los 24 productos del seed traen una ilustración propia (vectorial, hecha para el proyecto; no son fotos ni imágenes de terceros) en `web/public/img/productos/`. La web la sirve desde `/img/productos/<nombre>.svg`, y el seed arma la ruta a partir del nombre del producto: minúsculas, sin tildes y con guiones (`Gaseosa cola 2,25 L` pasa a `gaseosa-cola-2-25-l.svg`). La misma regla la valida `ProductRules.IsLocalImagePath`, así que un producto nuevo del admin puede usar `/img/productos/<nombre>.svg` (también `.png`, `.jpg`, `.jpeg` o `.webp`) o una URL `http`/`https`.

- **Sin imagen o imagen que no carga:** la tienda muestra el recuadro "Imagen" en lugar del icono roto.
- **Caché:** nginx cachea las imágenes una semana (no tienen hash en el nombre, así que no se cachean "para siempre").
- **Cambiar o agregar una imagen del seed:** copiar el archivo a `web/public/img/productos/` y, como el seed solo corre con la base vacía, recrear con `docker compose down -v` y `docker compose up -d --build`.
