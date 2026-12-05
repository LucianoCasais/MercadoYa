-- Datos de prueba alineados con el menu del catalogo:
-- 6 categorias raiz, 24 subcategorias, 96 hojas y 24 productos (el acta pide al menos 20).

INSERT INTO catalogo."Category" ("Name","ParentId") VALUES
  ('Almacén', NULL),
  ('Bebidas', NULL),
  ('Lácteos y Frescos', NULL),
  ('Carnicería', NULL),
  ('Verdulería', NULL),
  ('Limpieza y Perfumería', NULL);

-- Subcategorias: nivel 2, debajo de una raiz (nivel 1).
INSERT INTO catalogo."Category" ("Name","ParentId","Level","ParentLevel")
SELECT v.n, t."Id", 2, 1
FROM (VALUES
  ('Aceites y Vinagres','Almacén'),
  ('Fideos y Arroz','Almacén'),
  ('Yerba y Café','Almacén'),
  ('Galletitas','Almacén'),
  ('Sin alcohol','Bebidas'),
  ('Cervezas','Bebidas'),
  ('Vinos','Bebidas'),
  ('Aperitivos','Bebidas'),
  ('Lácteos','Lácteos y Frescos'),
  ('Quesos','Lácteos y Frescos'),
  ('Fiambres','Lácteos y Frescos'),
  ('Frescos','Lácteos y Frescos'),
  ('Vacuno','Carnicería'),
  ('Cerdo','Carnicería'),
  ('Pollo','Carnicería'),
  ('Embutidos','Carnicería'),
  ('Verduras','Verdulería'),
  ('Frutas','Verdulería'),
  ('Hojas y hierbas','Verdulería'),
  ('Secos','Verdulería'),
  ('Limpieza del hogar','Limpieza y Perfumería'),
  ('Lavandería','Limpieza y Perfumería'),
  ('Cuidado personal','Limpieza y Perfumería'),
  ('Perfumería','Limpieza y Perfumería')
) AS v(n,top)
JOIN catalogo."Category" t ON t."Name" = v.top AND t."ParentId" IS NULL;

-- Hojas: nivel 3, debajo de una subcategoria (nivel 2).
INSERT INTO catalogo."Category" ("Name","ParentId","Level","ParentLevel")
SELECT v.n, s."Id", 3, 2
FROM (VALUES
  ('Aceite de girasol','Aceites y Vinagres','Almacén'),
  ('Aceite de oliva','Aceites y Vinagres','Almacén'),
  ('Vinagres','Aceites y Vinagres','Almacén'),
  ('Aderezos','Aceites y Vinagres','Almacén'),
  ('Fideos secos','Fideos y Arroz','Almacén'),
  ('Arroz','Fideos y Arroz','Almacén'),
  ('Harinas','Fideos y Arroz','Almacén'),
  ('Legumbres','Fideos y Arroz','Almacén'),
  ('Yerba mate','Yerba y Café','Almacén'),
  ('Café','Yerba y Café','Almacén'),
  ('Té y mate cocido','Yerba y Café','Almacén'),
  ('Azúcar y edulcorantes','Yerba y Café','Almacén'),
  ('Galletitas de agua','Galletitas','Almacén'),
  ('Galletitas dulces','Galletitas','Almacén'),
  ('Snacks','Galletitas','Almacén'),
  ('Cereales','Galletitas','Almacén'),
  ('Gaseosas','Sin alcohol','Bebidas'),
  ('Aguas y sodas','Sin alcohol','Bebidas'),
  ('Jugos','Sin alcohol','Bebidas'),
  ('Isotónicas','Sin alcohol','Bebidas'),
  ('Rubias','Cervezas','Bebidas'),
  ('Rojas y negras','Cervezas','Bebidas'),
  ('Sin alcohol','Cervezas','Bebidas'),
  ('Latas y packs','Cervezas','Bebidas'),
  ('Tintos','Vinos','Bebidas'),
  ('Blancos','Vinos','Bebidas'),
  ('Espumantes','Vinos','Bebidas'),
  ('Rosados','Vinos','Bebidas'),
  ('Fernet','Aperitivos','Bebidas'),
  ('Vermut','Aperitivos','Bebidas'),
  ('Licores','Aperitivos','Bebidas'),
  ('Whisky y gin','Aperitivos','Bebidas'),
  ('Leches','Lácteos','Lácteos y Frescos'),
  ('Yogures','Lácteos','Lácteos y Frescos'),
  ('Postres','Lácteos','Lácteos y Frescos'),
  ('Manteca y crema','Lácteos','Lácteos y Frescos'),
  ('Cremosos','Quesos','Lácteos y Frescos'),
  ('Duros','Quesos','Lácteos y Frescos'),
  ('Untables','Quesos','Lácteos y Frescos'),
  ('Rallados','Quesos','Lácteos y Frescos'),
  ('Jamón cocido','Fiambres','Lácteos y Frescos'),
  ('Salames','Fiambres','Lácteos y Frescos'),
  ('Panceta','Fiambres','Lácteos y Frescos'),
  ('Paletas','Fiambres','Lácteos y Frescos'),
  ('Pastas frescas','Frescos','Lácteos y Frescos'),
  ('Huevos','Frescos','Lácteos y Frescos'),
  ('Tapas y masas','Frescos','Lácteos y Frescos'),
  ('Comidas listas','Frescos','Lácteos y Frescos'),
  ('Asado','Vacuno','Carnicería'),
  ('Cortes para horno','Vacuno','Carnicería'),
  ('Milanesas','Vacuno','Carnicería'),
  ('Carne picada','Vacuno','Carnicería'),
  ('Bondiola','Cerdo','Carnicería'),
  ('Costillas','Cerdo','Carnicería'),
  ('Matambre','Cerdo','Carnicería'),
  ('Chorizos','Cerdo','Carnicería'),
  ('Pechuga','Pollo','Carnicería'),
  ('Muslos','Pollo','Carnicería'),
  ('Pollo entero','Pollo','Carnicería'),
  ('Alitas','Pollo','Carnicería'),
  ('Chorizos','Embutidos','Carnicería'),
  ('Morcillas','Embutidos','Carnicería'),
  ('Salchichas','Embutidos','Carnicería'),
  ('Hamburguesas','Embutidos','Carnicería'),
  ('Papa y batata','Verduras','Verdulería'),
  ('Cebolla y ajo','Verduras','Verdulería'),
  ('Tomate','Verduras','Verdulería'),
  ('Zapallo y zanahoria','Verduras','Verdulería'),
  ('Manzanas y peras','Frutas','Verdulería'),
  ('Cítricos','Frutas','Verdulería'),
  ('Bananas','Frutas','Verdulería'),
  ('Frutas de estación','Frutas','Verdulería'),
  ('Lechuga','Hojas y hierbas','Verdulería'),
  ('Acelga y espinaca','Hojas y hierbas','Verdulería'),
  ('Perejil','Hojas y hierbas','Verdulería'),
  ('Aromáticas','Hojas y hierbas','Verdulería'),
  ('Frutos secos','Secos','Verdulería'),
  ('Frutas desecadas','Secos','Verdulería'),
  ('Semillas','Secos','Verdulería'),
  ('Legumbres a granel','Secos','Verdulería'),
  ('Detergentes','Limpieza del hogar','Limpieza y Perfumería'),
  ('Lavandina','Limpieza del hogar','Limpieza y Perfumería'),
  ('Limpiadores de piso','Limpieza del hogar','Limpieza y Perfumería'),
  ('Desodorantes de ambiente','Limpieza del hogar','Limpieza y Perfumería'),
  ('Jabón en polvo','Lavandería','Limpieza y Perfumería'),
  ('Suavizantes','Lavandería','Limpieza y Perfumería'),
  ('Quitamanchas','Lavandería','Limpieza y Perfumería'),
  ('Jabón líquido','Lavandería','Limpieza y Perfumería'),
  ('Shampoo','Cuidado personal','Limpieza y Perfumería'),
  ('Jabones','Cuidado personal','Limpieza y Perfumería'),
  ('Desodorantes','Cuidado personal','Limpieza y Perfumería'),
  ('Cuidado bucal','Cuidado personal','Limpieza y Perfumería'),
  ('Perfumes','Perfumería','Limpieza y Perfumería'),
  ('Cremas','Perfumería','Limpieza y Perfumería'),
  ('Maquillaje','Perfumería','Limpieza y Perfumería'),
  ('Cuidado capilar','Perfumería','Limpieza y Perfumería')
) AS v(n,sub,top)
JOIN catalogo."Category" t ON t."Name" = v.top AND t."ParentId" IS NULL
JOIN catalogo."Category" s ON s."Name" = v.sub AND s."ParentId" = t."Id";

-- ImageUrl: ilustracion en web/public/img/productos/<nombre en minusculas con guiones>.svg (misma regla que ProductRules.IsLocalImagePath).
INSERT INTO catalogo."Product" ("Name","Description","PriceCents","Stock","CategoryId","ImageUrl")
SELECT v.n, v.d, v.p, v.s, l."Id",
       '/img/productos/' || trim(both '-' from regexp_replace(lower(translate(v.n, 'áéíóúñ', 'aeioun')), '[^a-z0-9]+', '-', 'g')) || '.svg'
FROM (VALUES
  ('Yerba mate 1 kg','Yerba mate tradicional con palo',480000,12,'Almacén','Yerba y Café','Yerba mate'),
  ('Café molido 250 g','Café molido tostado',520000,20,'Almacén','Yerba y Café','Café'),
  ('Té en saquitos x25','Té negro en saquitos',180000,35,'Almacén','Yerba y Café','Té y mate cocido'),
  ('Fideos mostachol 500 g','Fideos secos de trigo',130000,40,'Almacén','Fideos y Arroz','Fideos secos'),
  ('Arroz largo fino 1 kg','Arroz blanco largo fino',210000,30,'Almacén','Fideos y Arroz','Arroz'),
  ('Aceite de girasol 900 ml','Aceite de girasol',290000,25,'Almacén','Aceites y Vinagres','Aceite de girasol'),
  ('Vinagre de alcohol 500 ml','Vinagre de alcohol',90000,28,'Almacén','Aceites y Vinagres','Vinagres'),
  ('Galletitas de agua 300 g','Galletitas de agua',110000,48,'Almacén','Galletitas','Galletitas de agua'),
  ('Gaseosa cola 2,25 L','Gaseosa sabor cola',230000,40,'Bebidas','Sin alcohol','Gaseosas'),
  ('Agua mineral 2 L','Agua sin gas',110000,60,'Bebidas','Sin alcohol','Aguas y sodas'),
  ('Cerveza rubia 1 L','Cerveza rubia retornable',250000,24,'Bebidas','Cervezas','Rubias'),
  ('Vino tinto malbec 750 ml','Vino tinto malbec',420000,18,'Bebidas','Vinos','Tintos'),
  ('Leche entera 1 L','Leche entera larga vida',140000,30,'Lácteos y Frescos','Lácteos','Leches'),
  ('Yogur natural 190 g','Yogur natural firme',90000,25,'Lácteos y Frescos','Lácteos','Yogures'),
  ('Queso cremoso 300 g','Queso cremoso en barra',320000,15,'Lácteos y Frescos','Quesos','Cremosos'),
  ('Asado de tira 1 kg','Asado de tira vacuno',980000,10,'Carnicería','Vacuno','Asado'),
  ('Carne picada 500 g','Carne picada común',390000,14,'Carnicería','Vacuno','Carne picada'),
  ('Pechuga de pollo 1 kg','Pechuga sin hueso',560000,14,'Carnicería','Pollo','Pechuga'),
  ('Tomate perita 1 kg','Tomate perita fresco',240000,22,'Verdulería','Verduras','Tomate'),
  ('Bananas 1 kg','Bananas de estación',190000,18,'Verdulería','Frutas','Bananas'),
  ('Lechuga criolla','Lechuga criolla fresca',120000,20,'Verdulería','Hojas y hierbas','Lechuga'),
  ('Detergente 750 ml','Detergente para vajilla',220000,18,'Limpieza y Perfumería','Limpieza del hogar','Detergentes'),
  ('Lavandina 1 L','Lavandina concentrada',140000,26,'Limpieza y Perfumería','Limpieza del hogar','Lavandina'),
  ('Shampoo 400 ml','Shampoo uso diario',360000,16,'Limpieza y Perfumería','Cuidado personal','Shampoo')
) AS v(n,d,p,s,top,sub,leaf)
JOIN catalogo."Category" t ON t."Name" = v.top  AND t."ParentId" IS NULL
JOIN catalogo."Category" s ON s."Name" = v.sub  AND s."ParentId" = t."Id"
JOIN catalogo."Category" l ON l."Name" = v.leaf AND l."ParentId" = s."Id";

-- Stock con el que nace cada producto de prueba: primer movimiento de su historial, hecho por el sistema.
INSERT INTO catalogo."StockMovement" ("ProductId","Delta","Reason","ActorType","ActorName")
SELECT "Id","Stock",'Inicial','Sistema','Datos de prueba (seed)' FROM catalogo."Product";
