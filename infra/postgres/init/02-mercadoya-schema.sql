-- BD mercadoya: esquemas `catalogo` (Catalogo + Inventario) y `pedidos` (Pedidos).
-- Importes en centavos (bigint). Los modulos se vinculan por identificadores.
-- Product no tiene columna de version: si dos admins editan el mismo producto, la API compara una huella de los datos
-- (ProductRules.Version) con la fila bloqueada y el segundo recibe 409.
CREATE SCHEMA IF NOT EXISTS catalogo;
CREATE SCHEMA IF NOT EXISTS pedidos;

-- Busqueda "contiene" por nombre con indice de trigramas (ver ix_product_search). Extension incluida en PostgreSQL.
CREATE EXTENSION IF NOT EXISTS pg_trgm;

-- Arbol de categorias (Categoria > Subcategoria > Hoja) para clasificar los productos. "ParentId" NULL = categoria raiz.
-- Level: 1 raiz, 2 subcategoria, 3 hoja. La clave foranea compuesta (ParentId, ParentLevel) -> (Id, Level) obliga a que cada
-- categoria este exactamente un nivel debajo de su padre: asi no puede haber ciclos (A -> B -> A, ni una categoria madre de si
-- misma) ni mas de 3 niveles. MATCH FULL: o tiene padre y nivel del padre, o no tiene ninguno de los dos.
CREATE TABLE catalogo."Category" (
  "Id"          integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  "Name"        varchar(80) NOT NULL CHECK ("Name" ~ '\S'),          -- al menos un caracter que no sea espacio
  "ParentId"    integer,
  "Level"       smallint NOT NULL DEFAULT 1 CHECK ("Level" BETWEEN 1 AND 3),
  "ParentLevel" smallint,
  CONSTRAINT ux_category_id_level UNIQUE ("Id", "Level"),             -- destino de la clave foranea compuesta
  CONSTRAINT fk_category_parent FOREIGN KEY ("ParentId", "ParentLevel")
    REFERENCES catalogo."Category" ("Id", "Level") MATCH FULL,
  CONSTRAINT ck_category_level CHECK (("ParentId" IS NULL AND "Level" = 1) OR ("ParentId" IS NOT NULL AND "Level" = "ParentLevel" + 1)),
  -- Sin nombres repetidos entre hermanas. NULLS NOT DISTINCT: tampoco entre raices (en un UNIQUE comun, los NULL no chocan).
  -- Tambien sirve de indice de la clave foranea (su primera columna es ParentId).
  CONSTRAINT ux_category_parent_name UNIQUE NULLS NOT DISTINCT ("ParentId", "Name")
);

-- Validaciones que tambien hace la API (ProductRules), para que la base las garantice ante scripts u otros servicios.
CREATE TABLE catalogo."Product" (
  "Id"          integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  "Name"        varchar(150) NOT NULL CHECK ("Name" ~ '\S'),         -- al menos un caracter que no sea espacio
  "Description" varchar(2000) NOT NULL DEFAULT '',
  "PriceCents"  bigint NOT NULL CHECK ("PriceCents" > 0),
  "Stock"       integer NOT NULL CHECK ("Stock" >= 0),   -- nunca negativo: respalda la reserva atomica
  "CategoryId"  integer NOT NULL REFERENCES catalogo."Category"("Id"),
  -- URL http(s) o imagen servida por la web (/img/productos/<nombre-en-minusculas>.<svg|png|jpg|jpeg|webp>)
  "ImageUrl"    varchar(500) CHECK ("ImageUrl" ~* '^https?://\S+$'
                                    OR "ImageUrl" ~ '^/img/productos/[a-z0-9]+(-[a-z0-9]+)*\.(svg|png|jpg|jpeg|webp)$'),
  "Active"      boolean NOT NULL DEFAULT true            -- baja logica
);
-- Listado paginado de la tienda y del admin: ORDER BY "Name", "Id" (la tienda filtra ademas por "Active").
CREATE INDEX ix_product_name ON catalogo."Product" ("Name", "Id");
-- Busqueda por nombre sin tildes: la misma expresion que arma SearchText (translate(lower(Name), ...) LIKE '%texto%').
-- Si cambian las cadenas de SearchText hay que cambiarlas aca (lo controla un test).
CREATE INDEX ix_product_search ON catalogo."Product"
  USING gin (translate(lower("Name"), 'áàäâãéèëêíìïîóòöôõúùüû', 'aaaaaeeeeiiiiooooouuuu') gin_trgm_ops);
-- Sin indice por "CategoryId": ninguna consulta busca productos por categoria (el acta deja fuera el filtro por categoria del
-- catalogo) y las categorias no se borran, asi que la clave foranea tampoco lo necesita.

-- Historial de stock. Quien hizo cada movimiento:
--   Admin    alta de un producto (Inicial) y ajuste manual (Ajuste), con su usuario de Keycloak (ActorId = claim sub) y su nombre.
--   Sistema  reservas, liberaciones y cancelaciones de pedidos (llegan por los endpoints internos) y el stock del seed.
--            Llevan el OrderId: quien cancelo un pedido queda en pedidos."OrderStatusHistory".
CREATE TABLE catalogo."StockMovement" (
  "Id"        bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  "ProductId" integer NOT NULL REFERENCES catalogo."Product"("Id"),
  "Delta"     integer NOT NULL CHECK ("Delta" <> 0),
  "Reason"    varchar(20) NOT NULL CHECK ("Reason" IN ('Inicial','Ajuste','Venta','Liberacion','Cancelacion')),
  "OrderId"   uuid,
  "ActorType" varchar(10) NOT NULL CHECK ("ActorType" IN ('Admin','Sistema')),
  "ActorId"   varchar(64),                               -- claim sub de Keycloak; solo para Admin
  "ActorName" varchar(150) NOT NULL,
  "CreatedAt" timestamptz NOT NULL DEFAULT now(),
  CHECK (("ActorType" = 'Admin') = ("ActorId" IS NOT NULL)),
  CHECK ("Reason" <> 'Ajuste' OR "ActorType" = 'Admin')  -- el ajuste manual siempre lo hace un admin
);
-- Historial de un producto, del movimiento mas nuevo al mas viejo (GET /api/v1/admin/products/{id}/stock/history).
CREATE INDEX ix_stockmovement_product ON catalogo."StockMovement" ("ProductId", "Id" DESC);

-- Status: Reservada (stock descontado, pedido en curso) -> Confirmada (cobro aprobado: vendida) o Liberada (stock devuelto).
-- Una Confirmada solo vuelve a Liberada si el admin cancela el pedido.
CREATE TABLE catalogo."StockReservation" (
  "OrderId"   uuid NOT NULL,
  "ProductId" integer NOT NULL REFERENCES catalogo."Product"("Id"),
  "Quantity"  integer NOT NULL CHECK ("Quantity" > 0),
  "Status"    varchar(10) NOT NULL CHECK ("Status" IN ('Reservada','Confirmada','Liberada')),
  "CreatedAt" timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY ("OrderId", "ProductId")                   -- idempotencia por pedido y producto
);

CREATE TABLE pedidos."Order" (
  "Id"             uuid PRIMARY KEY,
  "UserId"         varchar(64) NOT NULL,                 -- claim `sub` de Keycloak
  "BuyerName"      varchar(150) NOT NULL DEFAULT '',      -- nombre de quien compra, copiado del token al comprar
  "Status"         varchar(12) NOT NULL CHECK ("Status" IN ('Pendiente','Confirmado','Rechazado','Entregado','Cancelado')),
  "Reason"         varchar(20) CHECK ("Reason" IN ('SinStock','StockNoDisponible','PagoFallido','PagoNoDisponible','BrokerNoDisponible','Vencido')),
  "TotalCents"     bigint NOT NULL CHECK ("TotalCents" > 0),   -- un pedido siempre tiene productos de precio > 0, asi que su total nunca es 0
  -- Entrega y contacto: los indica el cliente al comprar y quedan congelados con el pedido. Mismos limites y formatos que
  -- DeliveryInfo en la API (el telefono admite digitos, espacios, guiones, parentesis y un + inicial; email: algo@dominio.ext).
  "DeliveryMethod"  varchar(10) NOT NULL CHECK ("DeliveryMethod" IN ('Retiro','Envio')),
  "DeliveryAddress" varchar(200) CHECK ("DeliveryAddress" IS NULL OR char_length(btrim("DeliveryAddress")) >= 5),
  "ContactPhone"    varchar(30) NOT NULL CHECK ("ContactPhone" ~ '^\+?[0-9 ()-]+$'
                                           AND char_length(regexp_replace("ContactPhone", '[^0-9]', '', 'g')) BETWEEN 8 AND 15),
  "ContactEmail"    varchar(150) NOT NULL CHECK ("ContactEmail" ~ '^[^@[:space:]]+@[^@[:space:]]+\.[^@[:space:]]+$'),
  "IdempotencyKey" varchar(100) NOT NULL,
  "CreatedAt"      timestamptz NOT NULL DEFAULT now(),
  "UpdatedAt"      timestamptz NOT NULL DEFAULT now(),
  "PublishedAt"    timestamptz NOT NULL DEFAULT now(),   -- ultima vez que se publico OrderRequested (alta o republicacion del barredor)
  "StockReleasePending" boolean NOT NULL DEFAULT false,  -- cancelado con el cobro ya devuelto, pero con el stock todavia sin liberar (lo termina el worker)
  UNIQUE ("UserId", "IdempotencyKey"),                   -- evita pedidos duplicados por doble clic
  CHECK (("Status" = 'Rechazado') = ("Reason" IS NOT NULL)),
  CHECK (("DeliveryMethod" = 'Envio') = ("DeliveryAddress" IS NOT NULL)),  -- la direccion existe solo si hay envio a domicilio
  CONSTRAINT ck_order_stockpending CHECK (NOT "StockReleasePending" OR "Status" = 'Cancelado')   -- la marca de stock pendiente solo existe en un pedido Cancelado
);
-- Listado del panel de admin: ORDER BY "CreatedAt" DESC, "Id" (los mas nuevos primero; el Id desempata para que la paginacion sea estable).
-- Sin filtro lo sirve ix_order_createdat y con filtro por estado, ix_order_status: ambos devuelven las filas ya ordenadas, sin sort.
-- No hay indice por usuario: ninguna consulta lista los pedidos de un usuario (se buscan por Id, o por la clave unica de idempotencia).
CREATE INDEX ix_order_createdat ON pedidos."Order" ("CreatedAt" DESC, "Id");
CREATE INDEX ix_order_status    ON pedidos."Order" ("Status", "CreatedAt" DESC, "Id");
-- El barredor del worker busca solo pedidos Pendiente sin publicar hace un rato: indice parcial, chico aunque haya muchos pedidos.
CREATE INDEX ix_order_pending ON pedidos."Order" ("PublishedAt") WHERE "Status" = 'Pendiente';
-- El worker busca los pedidos Cancelado a los que les falta liberar el stock: indice parcial, casi siempre vacio.
CREATE INDEX ix_order_stockrelease ON pedidos."Order" ("UpdatedAt") WHERE "StockReleasePending";

-- Historial de estados: una fila por cada cambio del pedido, el alta incluida ("FromStatus" NULL). Responde "que paso con este pedido,
-- quien lo cambio y cuando". La SAGA lo escribe en la MISMA sentencia que cambia el estado (CTE con UPDATE ... RETURNING), asi que el
-- estado y su historial no pueden quedar desparejos; la API (alta, admin, checkout sincrono) lo escribe en la misma transaccion.
-- Quien: Cliente (el comprador), Admin (el panel) o Sistema (la SAGA del worker o el checkout sincrono de la API). De una persona se
-- guarda tambien su id de Keycloak ("ActorId", el `sub` del token, que no cambia aunque cambie el nombre); el sistema no tiene id.
-- "Note" es el motivo que escribe el admin al cancelar un pedido (obligatorio en la cancelacion).
CREATE TABLE pedidos."OrderStatusHistory" (
  "Id"         bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  "OrderId"    uuid NOT NULL REFERENCES pedidos."Order"("Id") ON DELETE CASCADE,
  "FromStatus" varchar(12) CHECK ("FromStatus" IN ('Pendiente','Confirmado','Rechazado','Entregado','Cancelado')),
  "ToStatus"   varchar(12) NOT NULL CHECK ("ToStatus" IN ('Pendiente','Confirmado','Rechazado','Entregado','Cancelado')),
  "Reason"     varchar(20) CHECK ("Reason" IN ('SinStock','StockNoDisponible','PagoFallido','PagoNoDisponible','BrokerNoDisponible','Vencido')),
  "ActorType"  varchar(10) NOT NULL CHECK ("ActorType" IN ('Cliente','Admin','Sistema')),
  "ActorName"  varchar(150) NOT NULL,                    -- nombre del token (cliente o admin) o del componente (SAGA, checkout)
  "ActorId"    varchar(100),                             -- `sub` de Keycloak; NULL cuando lo hizo el sistema
  "Note"       varchar(200),                             -- motivo escrito por el admin (al cancelar)
  "CreatedAt"  timestamptz NOT NULL DEFAULT now(),
  CHECK (("FromStatus" IS NULL) = ("ToStatus" = 'Pendiente')),   -- sin estado anterior solo en el alta
  CHECK (("ToStatus" = 'Rechazado') = ("Reason" IS NOT NULL)),   -- el motivo acompana al rechazo, igual que en "Order"
  CHECK (("ActorType" = 'Sistema') = ("ActorId" IS NULL)),       -- las personas llevan id; el sistema, no
  CHECK ("Note" IS NULL OR length(btrim("Note")) BETWEEN 3 AND 200),
  CHECK ("ToStatus" <> 'Cancelado' OR "Note" IS NOT NULL)        -- no se cancela un pedido sin decir por que
);
CREATE INDEX ix_orderhistory_order ON pedidos."OrderStatusHistory" ("OrderId", "Id");   -- el historial se lee por pedido, en orden de escritura

CREATE TABLE pedidos."OrderItem" (
  "OrderId"        uuid NOT NULL REFERENCES pedidos."Order"("Id") ON DELETE CASCADE,
  "ProductId"      integer NOT NULL,                      -- solo identificador: sin FK entre modulos
  "ProductName"    varchar(150) NOT NULL,                 -- precio y nombre congelados al comprar
  "UnitPriceCents" bigint NOT NULL CHECK ("UnitPriceCents" > 0),
  "Quantity"       integer NOT NULL CHECK ("Quantity" BETWEEN 1 AND 99),   -- 99 = CheckoutService.MaxQuantityPerLine (un test controla que no se separen)
  PRIMARY KEY ("OrderId", "ProductId")
);
