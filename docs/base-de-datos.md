# MercadoYa — Base de datos: bases, esquemas y convención de nombres

> **Estado:** implementado. La fuente de verdad son los scripts de [`infra/postgres/init/`](../infra/postgres/init/). No hay migraciones: un cambio de esquema exige `docker compose down -v`, que borra los datos.
> **Documentos relacionados:** [`catalogo-er.md`](./catalogo-er.md) (catálogo e inventario) · [`pedidos-er.md`](./pedidos-er.md) (pedidos) · [`grpc-pagos.md`](./grpc-pagos.md) (pagos) · [`contratos.md`](./contratos.md)

## 1. Bases, esquemas y dueños

Un solo servidor PostgreSQL 16 (contenedor `postgres`) con tres bases:

| Base | Esquema | Tablas | Módulo dueño | Quién se conecta |
|---|---|---|---|---|
| `mercadoya` | `catalogo` | `Category`, `Product` | Catálogo | `api` |
| `mercadoya` | `catalogo` | `StockMovement`, `StockReservation` | Inventario | `api` |
| `mercadoya` | `pedidos` | `Order`, `OrderItem`, `OrderStatusHistory` | Pedidos | `api` y `worker` |
| `payments` | `public` | `PaymentRecord` | Pagos | `payments` |
| `keycloak` | Los de Keycloak | Las crea y las maneja Keycloak | Seguridad | `keycloak` |

- **Catálogo e Inventario, Pedidos y Pagos no se leen las tablas ni tienen claves foráneas entre sí.** Pedidos guarda el `ProductId`, pide los precios por una interfaz (`IProductLookup`) y el stock por la API interna (`/internal/v1/stock/**`), e Inventario guarda el `OrderId` sin referencia a `pedidos`. Así Pedidos y Pagos se pueden separar sin desarmar la base.
- **Catálogo e Inventario comparten el esquema `catalogo`**, porque el stock es una columna de `Product`: Inventario la actualiza al reservar, devolver y ajustar, y Catálogo guarda el movimiento `Inicial` al dar de alta un producto, en la misma transacción. Cada uno tiene su `DbContext` y las claves foráneas a `Product` impiden movimientos o reservas de un producto que no existe.
- **Pagos tiene base propia** (*base de datos por servicio*): nadie más la lee. Hace de pasarela de pago externa ([`alcance-y-justificacion.md`](./alcance-y-justificacion.md), sección 2).
- **Un solo usuario de base, `mercadoya`**, para todos los servicios, con la contraseña `POSTGRES_PASSWORD` del `.env` ([`revision-secretos.md`](./revision-secretos.md)). Es una simplificación de desarrollo: en producción cada servicio tendría su propio usuario, con permisos solo sobre su esquema o su base.

## 2. Scripts de creación

| Script | Qué hace |
|---|---|
| `01-databases.sql` | Crea las bases `payments` y `keycloak`. La base `mercadoya` la crea la imagen (`POSTGRES_DB`) |
| `02-mercadoya-schema.sql` | Esquemas `catalogo` y `pedidos`, extensión `pg_trgm` y las 7 tablas con sus restricciones e índices |
| `03-seed.sql` | Datos de prueba: 6 categorías raíz, 24 subcategorías, 96 hojas y 24 productos con su stock inicial |
| `04-payments-schema.sql` | Tabla `PaymentRecord` en la base `payments` |

- **Corren una sola vez**, cuando el volumen de PostgreSQL está vacío (así funciona la imagen oficial). Para aplicar un cambio: `docker compose down -v` (borra todos los datos) y `docker compose up -d --build`.
- **Los tests usan los mismos scripts.** Los de integración levantan un PostgreSQL descartable (Testcontainers) y le aplican `02` (`PostgresFixture`) o `04` (`PaymentsDbFixture`). El esquema que se prueba es el mismo que se despliega.

## 3. Convención de nombres

| Elemento | Convención | Ejemplos |
|---|---|---|
| Esquemas | Minúsculas, uno por módulo o grupo de módulos | `catalogo`, `pedidos` |
| Tablas | PascalCase, en inglés y en singular, igual que la clase de C# | `Product`, `StockMovement`, `Order` |
| Columnas | PascalCase, igual que la propiedad de C# | `PriceCents`, `CreatedAt` |
| Clave primaria | `Id`, o compuesta cuando la fila es "de un pedido y un producto" | `Id`; `(OrderId, ProductId)` |
| Referencias (a otra tabla, a otro módulo o al usuario de Keycloak) | `<Entidad>Id` | `CategoryId`, `ProductId`, `OrderId`, `UserId` |
| Importes | `<Nombre>Cents`, `bigint` en centavos | `PriceCents`, `TotalCents`, `AmountCents` |
| Fechas | `<Evento>At`, `timestamptz` (guarda el instante exacto, en UTC) | `CreatedAt`, `UpdatedAt`, `PublishedAt`, `RefundedAt` |
| Quién hizo algo | `ActorType`, `ActorId` (el `sub` de Keycloak, solo de personas) y `ActorName` | `StockMovement`, `OrderStatusHistory` |
| Estados y motivos | `varchar` con lista cerrada (`CHECK … IN`), en español sin tildes y en PascalCase: son los nombres de los `enum` de C# y los mismos valores que devuelve la API | `Pendiente`, `PagoNoDisponible`, `Liberacion` |
| Índices | `ix_<tabla>_<para qué>`; `ux_` si es único | `ix_product_search`, `ix_order_pending`, `ux_category_parent_name` |
| Restricciones con nombre propio | `fk_` (clave foránea) o `ck_` (CHECK), más la tabla y para qué | `fk_category_parent`, `ck_category_level` |
| Restricciones sin nombre propio | El que pone PostgreSQL: `<Tabla>_<columna>_check`, `_fkey`, `_pkey`, `_key` | `Product_Stock_check`, `Product_CategoryId_fkey` |

### 3.1 Por qué PascalCase entre comillas (decisión justificada)

PostgreSQL pasa a minúsculas todo nombre escrito sin comillas. Con nombres en PascalCase, el SQL que se escribe a mano tiene que llevarlos entre comillas dobles (`"Order"`, `"UserId"`). Se evaluó pasar a `snake_case` y se decidió mantener la convención, por estas razones:

- **EF Core usa los nombres tal cual.** Tabla = clase y columna = propiedad, sin configurar cada columna. Con `snake_case` habría que mapear cada nombre (`HasColumnName`) o sumar un paquete (`EFCore.NamingConventions`), y reescribir los scripts, el SQL escrito a mano del código (el `UPDATE … RETURNING` de la SAGA, la reserva de stock, el barredor con `FOR UPDATE SKIP LOCKED`) y los tests que escriben SQL.
- **Un solo nombre en todos lados.** `PriceCents` es igual en C#, en SQL, en los logs y en la documentación; en el JSON de la API es `priceCents`, la misma palabra en camelCase.
- **Solo lo paga quien escribe SQL a mano** (scripts, diagnóstico y tests de restricciones), y el error es inmediato. Como todos los nombres tienen mayúsculas, olvidar las comillas da siempre un error claro (sección 4), nunca un resultado equivocado en silencio. Las consultas para copiar de `docs/` (los bloques de código) ya llevan las comillas. Dentro del texto, las sentencias resumidas van sin comillas para que se lean mejor (`WHERE Status = 'Pendiente'`).
- **`Order` es palabra reservada.** Sin comillas, `SELECT * FROM Order` es un error de sintaxis. Con esta convención va siempre entre comillas y con su esquema (`pedidos."Order"`). Renombrar solo esa tabla (`Orders`, `PurchaseOrder`) no evitaría las comillas en las demás tablas, y el nombre dejaría de coincidir con la clase de C#.

### 3.2 Nombres de las restricciones

- **Con nombre propio**, las que abarcan varias columnas y tienen que explicarse solas: `ux_category_id_level`, `fk_category_parent`, `ck_category_level` y `ux_category_parent_name`.
- **Las demás llevan el nombre que pone PostgreSQL.** En una restricción de una sola columna ese nombre ya dice la tabla y la columna: si falla `Product_Stock_check`, el problema es el stock del producto.
- **Limitación conocida:** los `CHECK` de varias columnas sin nombre propio quedan numerados (`StockMovement_check`, `StockMovement_check1`, `Order_check`, `Order_check1`, `OrderStatusHistory_check` a `OrderStatusHistory_check3`, `PaymentRecord_check` y `PaymentRecord_check1`). El error dice la tabla, pero no cuál de las reglas falló; la definición de cada uno se ve con `\d catalogo."StockMovement"`. Conviene darles nombre (`ck_<tabla>_<regla>`) en el próximo cambio de esquema.

## 4. SQL a mano

```sql
-- Nombres en PascalCase entre comillas dobles, y siempre con el esquema
SELECT "Id", "Name", "Stock" FROM catalogo."Product" WHERE "Stock" < 5 ORDER BY "Stock";

-- "Order" es palabra reservada: siempre entre comillas
SELECT "Status", count(*) FROM pedidos."Order" GROUP BY "Status";

-- Los valores (estados y motivos) son texto: comillas simples
SELECT left("Id"::text, 8) AS pedido, "Reason" FROM pedidos."Order" WHERE "Status" = 'Rechazado';
```

Qué responde PostgreSQL si faltan las comillas (comprobado el 05/12/2026):

| Si se escribe | PostgreSQL responde |
|---|---|
| `SELECT * FROM Order;` | `syntax error at or near "Order"` |
| `SELECT count(*) FROM catalogo.Product;` | `relation "catalogo.product" does not exist` |
| `... FROM catalogo."Product" WHERE Stock > 0;` | `column "stock" does not exist` |

Para conectarse: `docker compose exec postgres psql -U mercadoya -d mercadoya` (o `-d payments`). Dentro de `psql`, `\d catalogo."Product"` muestra las columnas, las restricciones y los índices de la tabla. Desde PowerShell la consulta se pasa por la entrada estándar, con las comillas dobles duplicadas (ejemplo en [`pruebas-de-fallo.md`](./pruebas-de-fallo.md), sección 2).

## 5. Diccionario de datos y reglas en la base

| Tablas | Diccionario |
|---|---|
| `Category`, `Product`, `StockMovement`, `StockReservation` | [`catalogo-er.md`](./catalogo-er.md), sección 2.1 |
| `Order`, `OrderItem`, `OrderStatusHistory` | [`pedidos-er.md`](./pedidos-er.md) |
| `PaymentRecord` | [`grpc-pagos.md`](./grpc-pagos.md), sección 5.1 |

**Las reglas también están en la base.** Nombres con al menos un carácter visible, largos máximos, formatos (imagen, teléfono, email), estados y motivos de una lista cerrada, precios y totales mayores que 0, stock nunca negativo y la coherencia entre columnas (el motivo solo en los rechazos, `ActorId` solo de personas). La API valida antes y responde 400 con un mensaje por campo; la base es la última barrera ante un script u otro servicio. Comprueban que la tabla rechaza lo mismo que la API:

- **Catálogo:** `CatalogSchemaTests`.
- **Pedidos:** `OrderTableRulesTests`, `OrderDeliveryStoreTests` y `OrderHistoryStoreTests`.
- **Pagos:** `PaymentProcessorTests`.
- **Textos con emojis, NUL y caracteres de control:** `TextParityStoreTests`.
