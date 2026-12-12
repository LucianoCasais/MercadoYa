# MercadoYa — Manual de usuario

Guía para usar la tienda (clientes) y el panel de administración (administradores). Los textos entre comillas son los que muestra la pantalla.

**Contenido**

1. [Qué es MercadoYa](#1-qué-es-mercadoya)
2. [Cómo ingresar](#2-cómo-ingresar)
3. [Guía del cliente](#3-guía-del-cliente)
4. [Guía del administrador](#4-guía-del-administrador)
5. [Mensajes y problemas frecuentes](#5-mensajes-y-problemas-frecuentes)
6. [Preguntas frecuentes](#6-preguntas-frecuentes)

## 1. Qué es MercadoYa

Consiste en un catálogo web de comercio de barrio con un panel de administración. Los **clientes** buscan productos, arman un carrito y compran con un **pago simulado** (no se cobra dinero real ni se piden datos de tarjeta). Los **administradores** cargan y editan productos, controlan el stock y gestionan los pedidos.

| Perfil | Qué puede hacer |
|---|---|
| **Visitante** (sin sesión) | Ver el catálogo, buscar, ver el detalle de un producto y armar el carrito |
| **Cliente** | Todo lo anterior, más comprar y seguir sus pedidos |
| **Administrador** | Panel de administración: productos, stock y pedidos |

## 2. Cómo ingresar

| Qué | Dirección |
|---|---|
| Tienda y panel de administración | <http://localhost:3000> |

Si el sistema no está levantado, se inicia con un solo comando desde la carpeta del proyecto (ver el [README](../README.md)):

```bash
docker compose up -d --build
```

**Usuarios de prueba**

| Perfil | Usuario | Contraseña |
|---|---|---|
| Cliente | `cliente@mercadoya.local` | `Cliente123!` |
| Administrador | `admin@mercadoya.local` | `Admin123!` |

**Iniciar sesión.** Se hace con el botón **Ingresar** (arriba a la derecha). Te lleva a la pantalla de acceso del sistema de identidad (Keycloak); después de ingresar volvés a la tienda. Arriba aparece tu correo y el botón **Salir**.

**Crear una cuenta de cliente.** En la pantalla de acceso, elegí la opción de registro (*Register*), completá nombre, apellido, correo y contraseña. Las cuentas nuevas son siempre de **cliente**; las de administrador las crea el equipo técnico.

**Sesión vencida.** Si tu sesión caduca mientras usás la tienda, aparece arriba la barra "Tu sesión venció. Volvé a iniciar sesión para seguir donde estabas." con el botón **Ingresar**. Tu carrito no se pierde.

## 3. Guía del cliente

### 3.1 Ver el catálogo y buscar

![Catálogo de productos](img/manual/01-catalogo.png)

- La pantalla inicial es el **Catálogo**: una grilla con la imagen, el nombre, el precio y el botón **Agregar** de cada producto.
- **Buscar:** escribí en el campo "Buscar productos" de la barra superior. Los resultados se actualizan solos. La búsqueda no distingue mayúsculas ni tildes: "cafe" encuentra "Café".
- **Paginar:** abajo están los botones **Anterior** y **Siguiente** ("Página 1 de 2").
- Si no hay coincidencias ves "No encontramos productos para …" con el botón **Ver todo el catálogo**.
- Un producto sin stock muestra el botón deshabilitado **Sin stock**.

### 3.2 Ver un producto

![Detalle de un producto](img/manual/02-producto.png)

Al hacer clic en el nombre de un producto se abre su detalle: precio, descripción y "Stock disponible: N unidades". Desde ahí se agrega al carrito (**Agregar al carrito**) y, si ya hay unidades agregadas, aparece **Ver carrito**. Con **Catálogo** en la ruta de arriba volvés al listado.

### 3.3 Armar el carrito

![Carrito](img/manual/03-carrito.png)

- El botón **Carrito (N)** de la barra superior muestra cuántos productos llevás.
- En el carrito cambiás la cantidad con **−** y **+**, quitás un producto con **Quitar** o vaciás todo con **Vaciar carrito**.
- No se puede superar el stock disponible: ves "No hay más stock disponible."
- El carrito se guarda en tu navegador (por usuario): no hace falta iniciar sesión para armarlo.
- El carrito es el **paso 1** de la compra (la barra de pasos se ve arriba). **Continuar** lleva al paso 2 del checkout. Si no iniciaste sesión, recién ahí te pide ingresar y después vuelve al mismo punto, con el carrito intacto.
- Comprar es una función de **cliente**: un usuario administrador puede armar el carrito, pero al continuar ve la pantalla de acceso denegado. Para comprar, usá una cuenta de cliente.

### 3.4 Comprar: el checkout en 5 pasos

La barra de avance muestra: **Revisar carrito → Datos del comprador → Pago simulado → Confirmar → Seguimiento** (el paso 2, además del nombre, pide los datos de entrega). El primer paso es el carrito (3.3); el checkout empieza en el paso 2.

| Paso | Qué hacer |
|---|---|
| 1. Revisar carrito | Es la pantalla del carrito (3.3): comprobar productos, cantidades y total, y apretar **Continuar** |
| 2. Datos del comprador y de entrega | Se muestran tu nombre y usuario. Hay que completar: **forma de entrega** (*Retiro en el local* o *Envío a domicilio*), la **dirección de entrega** (solo si elegís envío: de 5 a 200 caracteres), un **teléfono de contacto** (de 8 a 15 dígitos; se admiten espacios, guiones, paréntesis y un + inicial) y un **email de contacto** (se propone el de tu cuenta, pero lo podés cambiar). Los campos con error se marcan en rojo con el motivo y **Siguiente** no avanza hasta corregirlos. Si el pedido es rechazado y volvés al carrito para reintentarlo, los datos que cargaste siguen ahí, incluso si cambiás de productos; se pierden si vaciás el carrito o recargás la página |
| 3. Pago | "Pago simulado. No se cobra dinero real ni se piden datos de tarjeta." |
| 4. Confirmá tu compra | Resumen: "Vas a comprar N productos por $ …" con la forma de entrega, la dirección (si hay), el teléfono y el email. Apretá **Confirmar compra**. Si algún precio cambió desde que armaste el carrito, no se cobra nada: el resumen se actualiza con el total nuevo, se te avisa y confirmás de nuevo. Si quedó menos stock del que tenías en el carrito, la cantidad se ajusta y también se te avisa ("Queda 1 unidad de …: ajustamos la cantidad") |
| 5. Seguimiento | Se abre solo con el estado del pedido (ver 3.5) |

Se puede ir hacia atrás en cualquier paso con **Atrás** (desde el paso 2 vuelve al carrito). Mientras el pedido se envía, el botón dice "Procesando…" y queda deshabilitado, así que un doble clic no genera dos compras.

![Datos del comprador y de entrega (paso 2)](img/manual/04a-checkout-datos.png)

![Confirmar la compra](img/manual/04-checkout.png)

### 3.5 Seguir el pedido

La compra **no se resuelve al instante**: el sistema la procesa en segundo plano (reserva el stock y simula el cobro) y la pantalla de seguimiento se actualiza sola **cada segundo**. Normalmente tarda pocos segundos.

Mientras se procesa, el pedido figura **Pendiente**:

![Pedido pendiente](img/manual/05a-pedido-pendiente.png)

Cuando termina, la misma pantalla se actualiza con el resultado:

![Seguimiento de un pedido confirmado](img/manual/05-pedido-confirmado.png)

| Estado | Significa | Qué ves |
|---|---|---|
| **Pendiente** | El pedido se está procesando | "Estamos procesando tu pedido… Se actualiza solo cada 1 segundo." |
| **Confirmado** | Stock reservado y pago aprobado | "¡Compra confirmada! Podés volver a ver este pedido desde su enlace." |
| **Rechazado** | No se pudo completar la compra | "No pudimos completar tu compra." más el motivo (ver abajo) |
| **Entregado** | El administrador marcó el pedido como entregado | "Tu pedido fue entregado." |
| **Cancelado** | El administrador canceló el pedido | "El pedido fue cancelado." |

La pantalla también muestra el detalle (productos, precios, cantidades y total). **Guardá el enlace de la página**: con él podés volver a ver tu pedido cuando quieras.

**Motivos de rechazo**

| Mensaje | Qué pasó | Qué hacer |
|---|---|---|
| "No había stock suficiente de alguno de los productos." | Otro cliente compró antes las últimas unidades | Volver al carrito, ajustar o elegir otro producto |
| "El pago fue rechazado." | El pago simulado rechazó el importe | Reintentar o consultar con el comercio |
| "El servicio de pagos no está disponible en este momento." | El servicio de pagos no responde | Probar de nuevo en unos minutos |
| "No pudimos verificar el stock. Probá de nuevo en unos minutos." | El servicio de stock no respondió | Probar de nuevo en unos minutos |
| "No pudimos procesar el pedido en este momento. Probá de nuevo." | El sistema de mensajería no estaba disponible al crear el pedido | Probar de nuevo |
| "El pedido tardó demasiado en procesarse y venció. Si se había cobrado, el cobro se devolvió. Probá de nuevo." | Pasaron más de 15 minutos sin que el sistema lo resolviera (por ejemplo, estuvo detenido); al vencer se devuelve el cobro y el stock | Comprar de nuevo: es una compra nueva |

![Pedido rechazado](img/manual/06-pedido-rechazado.png)

Cuando un pedido termina **Rechazado**, **el carrito se restaura** con lo que habías elegido, para que puedas reintentar con **Volver al carrito**. En un rechazo no se descuenta stock ni se cobra.

**Si el pedido tarda más de lo normal.** Si pasan unos 30 segundos sin resultado, la pantalla avisa: "Tu pedido sigue en proceso y está tardando más de lo normal. No se perdió: actualizá el estado en unos instantes." y muestra el botón **Actualizar estado**. El pedido **no se pierde**: sigue en proceso y se resuelve apenas el sistema se normaliza. Si se cortó tu conexión, la pantalla avisa "Se perdió la conexión, reintentando." y sigue intentando sola.

### 3.6 Probar un pago rechazado (demostración)

El cobro es simulado y tiene una regla fija para poder probar el rechazo: **se rechazan los totales cuyos centavos terminan en 999** (por ejemplo **$ 9,99**, $ 19,99 o $ 129,99); el resto se aprueba. Para una demostración, el administrador crea un producto de **$ 9,99** (ver 4.2) y el cliente compra una unidad: el pedido termina **Rechazado** con "El pago fue rechazado." y el stock vuelve a su valor original.

## 4. Guía del administrador

Iniciá sesión con el usuario administrador. Aparece el botón **Panel admin** en la barra superior (o entrá a `/admin`). Un usuario sin rol de administrador que intente entrar ve la pantalla de acceso denegado (403).

El panel tiene un **menú lateral** con **Productos**, **Pedidos**, **Ver la tienda** y **Salir**.

### 4.1 Productos

![Panel de productos](img/manual/07-admin-productos.png)

La lista muestra nombre, categoría, precio, stock y estado (**Activo** o **Inactivo**) de cada producto, con búsqueda por nombre y paginación. Al volver de editar un producto o de ver su historial, la lista queda como estaba (la misma búsqueda y la misma página); con **Productos** en el menú se ve completa.

| Acción | Cómo | Resultado |
|---|---|---|
| **Buscar** | Escribir en "Buscar por nombre" | Filtra la lista |
| **Editar** | Botón **Editar** | Abre el formulario con los datos actuales |
| **Ajustar stock** | Botón **Ajustar stock** → ingresar un número (por ejemplo `10` o `-2`) → **Aplicar** | Suma o resta unidades. Muestra "Quedará en N" antes de aplicar. No permite dejar el stock en negativo |
| **Ver el historial de stock** | Botón **Historial** (o "Ver historial" al editar el producto) | Lista cada movimiento, del más nuevo al más viejo: fecha, motivo, cantidad, el stock que quedó, quién lo hizo y el pedido que lo originó |
| **Dar de baja** | Botón **Dar de baja** y confirmar | El producto deja de verse en la tienda ("quedó inactivo"). Los pedidos ya hechos no cambian |
| **Reactivar** | Botón **Reactivar** en un producto inactivo | Vuelve a estar a la venta |

![Historial de stock de un producto](img/manual/07a-admin-historial-stock.png)

**Cómo leer el historial de stock.** Cada fila es un cambio de stock:

| Motivo | Cuándo aparece | Quién figura |
|---|---|---|
| Stock inicial | Al dar de alta el producto | El admin que lo creó (o "Datos de prueba" en los productos de ejemplo) |
| Ajuste manual | Cada **Ajustar stock** | El admin que lo hizo |
| Venta | Un cliente compró: el stock se descuenta al reservarlo | "Procesamiento de pedidos" (sistema), con el número de pedido |
| Devolución (pedido rechazado o vencido) | El pago falló, un servicio no respondió o el pedido venció | "Procesamiento de pedidos", con el número de pedido |
| Devolución (pedido cancelado) | Un admin canceló el pedido | "Procesamiento de pedidos", con el número de pedido. Quién lo canceló se ve en el historial del pedido (sección 4.3) |

"Stock después" es el stock que quedó con ese movimiento; el de la primera fila coincide con el stock actual.

### 4.2 Crear o editar un producto

Con **Nuevo producto** (o **Editar**) se abre el formulario:

| Campo | Regla |
|---|---|
| **Nombre** (obligatorio) | Hasta 150 caracteres |
| **Descripción** | Hasta 2000 caracteres |
| **Precio ($)** (obligatorio) | Mayor a 0 y hasta $ 100.000.000, con hasta 2 decimales |
| **Stock inicial** (obligatorio, solo al crear) | Número entero entre 0 y 100.000. Después se cambia con **Ajustar stock** |
| **Categoría** (obligatorio) | Se elige de la lista de categorías |
| **Imagen** | Opcional. Una URL que empiece con `http://` o `https://`, o una imagen de la carpeta de la web, por ejemplo `/img/productos/yerba-mate-1-kg.svg` (nombre en minúsculas con guiones; `.svg`, `.png`, `.jpg`, `.jpeg` o `.webp`). Muestra una vista previa |
| **Activo** | Si está marcado, el producto se ve en la tienda |

Los errores se marcan en cada campo ("Revisá los datos marcados"). Al terminar, **Crear producto** o **Guardar cambios**.

**Si otro administrador cambió el producto mientras lo editabas** (lo guardó, lo dio de baja o lo reactivó), **Guardar cambios** no pisa lo que hizo: aparece el aviso "Otro admin lo modificó después de que lo abriste. Volvé a cargarlo y reintentá." con el botón **Recargar el producto**. Al recargar se ven los datos actuales; volvé a hacer tu cambio y guardá. Una venta del producto mientras editás no cuenta como cambio: el stock no es parte del formulario. Lo mismo pasa con **Reactivar** en el listado: si el producto había cambiado, se muestra el aviso y la fila se actualiza.

### 4.3 Pedidos

![Panel de pedidos](img/manual/08-admin-pedidos.png)

La lista muestra el pedido (los primeros 8 caracteres de su identificador), el comprador, la fecha, el total y el estado, con paginación.

- **Filtrar:** el selector **Estado** permite ver Todos o solo Pendiente, Confirmado, Rechazado, Entregado o Cancelado. **Actualizar** vuelve a consultar.
- **Ver detalle:** muestra el identificador completo, la última actualización, los productos con precios y cantidades y, si fue rechazado, el motivo ("Rechazado: Sin stock suficiente", "Pago rechazado", etc.). Debajo de los productos está **Entrega y contacto** (forma de entrega, dirección si es envío, teléfono y email que dejó el cliente; la lista también muestra la forma de entrega de cada pedido) y después el **Historial de estados**: una fila por cada cambio del pedido, con la fecha y hora, el cambio ("Pendiente → Confirmado"; el primero es "Alta del pedido"), el motivo (si fue un rechazo, la causa; si un administrador canceló, lo que escribió) y **quién** lo hizo: el cliente, un administrador (con su nombre) o el sistema (`SAGA (worker)` o `Checkout (API)`). Si cancelás o marcás un pedido como entregado, tu cambio aparece en el historial con tu nombre; si pasás el cursor sobre el nombre se ve el identificador de usuario.
- **Cambiar el estado:** solo los pedidos **Confirmados** tienen botones de acción:
  - **Marcar entregado:** el pedido pasa a Entregado.
  - **Cancelar:** abre un formulario donde **hay que escribir el motivo** (de 3 a 200 caracteres; el botón **Confirmar cancelación** no se habilita antes). Al confirmar, el pedido pasa a Cancelado, **se devuelve el cobro** y **se libera el stock reservado**; el motivo queda en el historial. No se puede deshacer. Si el servicio de pagos no responde, el pedido sigue Confirmado y aparece un aviso: esperá un momento y volvé a intentar, sin riesgo de devolver dos veces. Si el que no responde es el de stock, la cancelación tarda unos segundos pero se hace igual: el pedido queda Cancelado con el cobro devuelto y el sistema libera el stock solo, apenas el servicio vuelve a responder (lo revisa cada minuto). No hace falta reintentar.
  - **Si otra persona lo cambió antes:** si otro administrador ya entregó o canceló el mismo pedido, aparece un aviso (el pedido ya cambió de estado), la lista se actualiza y no se devuelve nada dos veces. Si el aviso dice que el pedido está en uso, esperá unos segundos y volvé a intentar.

Los pedidos **Pendientes** todavía los está procesando el sistema y no se pueden modificar (tampoco cancelar): se resuelven solos en segundos y, si el administrador los tocara a la vez que el sistema, los dos podrían pisarse. Si queda sin resolverse, el sistema lo vuelve a intentar solo a los 2 minutos y, si pasan 15 minutos, lo rechaza con el motivo "Venció sin procesarse (más de 15 minutos)": se devuelve el cobro si lo hubo y se libera el stock. Si ves uno por mucho tiempo, consultá a soporte técnico (ver [`mensajeria.md`](mensajeria.md#8-la-cola-de-mensajes-muertos-ordersdead)).

**Recorrido de un pedido:** nace **Pendiente** y lo resuelve el sistema: pasa a **Confirmado** (pago aprobado) o a **Rechazado** (estado final). Solo desde Confirmado interviene el administrador: **Entregado** o **Cancelado** (estados finales).

## 5. Mensajes y problemas frecuentes

| Mensaje | Causa probable | Qué hacer |
|---|---|---|
| "No pudimos conectar con el servidor. Revisá tu conexión y probá de nuevo." | Sin conexión o el sistema no está levantado | Revisar la conexión y reintentar. La web reintenta sola las lecturas |
| "El servicio no está disponible en este momento. Probá de nuevo en unos minutos." | Un servicio está caído o reiniciándose | Esperar unos minutos y usar **Reintentar** |
| "Tu sesión venció. Volvé a iniciar sesión para seguir donde estabas." | La sesión caducó | Apretar **Ingresar** |
| "Tu usuario no tiene permiso para hacer esto." / pantalla de acceso denegado | Entraste a una sección que no corresponde a tu perfil | Volver a la tienda; para el panel hace falta el perfil de administrador |
| "Algo salió mal" con el botón **Reintentar** | Falló la carga del catálogo | Apretar **Reintentar** |
| "Todavía no hay productos a la venta" | El catálogo está vacío | Volver más tarde |
| "No hay más stock disponible." | Pediste más unidades de las que hay | Reducir la cantidad |
| "Producto no encontrado" | El producto no existe o ya no está a la venta | Volver al catálogo |
| "Pedido no encontrado" | El pedido no existe o no es de tu cuenta | Volver al catálogo |

## 6. Preguntas frecuentes

**¿Se cobra dinero de verdad?** No. El pago es simulado: no se piden datos de tarjeta ni se mueve dinero.

**Confirmé la compra y dice "Pendiente". ¿Falló?** No. La compra se procesa en segundo plano y casi siempre se resuelve en pocos segundos; la pantalla se actualiza sola. Si tarda más de 30 segundos, usá **Actualizar estado**: el pedido no se pierde.

**¿Puedo cerrar la página mientras el pedido está Pendiente?** Sí. El pedido sigue procesándose. Volvé a abrir el enlace del pedido para ver el resultado.

**Mi pedido fue rechazado. ¿Se me descontó algo?** No. Si el pedido se rechaza, el stock reservado se devuelve y no hay cobro. El carrito se restaura para reintentar.

**Apreté dos veces "Confirmar compra". ¿Se compra dos veces?** No. El botón se deshabilita mientras se envía y, además, el sistema reconoce el reintento de la misma compra y no la duplica.

**¿Qué pasa si dos personas quieren comprar la última unidad?** Una la compra y la otra recibe un rechazo por falta de stock. Nunca se venden más unidades de las que hay.

**¿Dónde veo mis pedidos anteriores?** La tienda no tiene un historial de pedidos del cliente (queda fuera del alcance del proyecto). Cada pedido se consulta desde su enlace directo.

**Soy administrador y cancelé un pedido. ¿El stock vuelve?** Sí: al cancelar se devuelve el cobro, se libera el stock reservado y el catálogo se actualiza. Si en ese momento el servicio de stock no respondía, el pedido queda Cancelado igual y el stock vuelve solo cuando el servicio responde de nuevo (el sistema lo revisa cada minuto).
