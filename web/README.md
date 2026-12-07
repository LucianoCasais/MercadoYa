# Web (Angular)

Tienda y panel de administración de MercadoYa. Angular 22 (componentes standalone), Keycloak por `keycloak-js` (Authorization Code + PKCE) y nginx en Docker. El resto del sistema está en el [README de la raíz](../README.md).

## Cómo se corre

- **Con todo el sistema (lo habitual):** `docker compose up -d --build web` desde la raíz y abrir http://localhost:3000. La imagen compila Angular en modo producción y lo sirve con nginx (`Dockerfile`, `nginx.conf`).
- **En desarrollo, con recarga automática:** con la infraestructura y la api levantadas (`docker compose up -d`), desde esta carpeta:

  ```bash
  npm ci
  npm start          # ng serve en http://localhost:4200
  ```

  El client `web` de Keycloak acepta `http://localhost:4200/*` además del `:3000`.

Las URL de la API (`http://localhost:5001`) y de Keycloak (`http://localhost:8081`, realm `mercadoya`, client `web`) están en `src/app/core/config.ts`.

## Estructura de `src/app`

| Carpeta | Contenido |
|---|---|
| `tienda/` | Catálogo, producto, carrito, checkout y seguimiento del pedido |
| `admin/` | Panel: productos (alta, edición, baja, ajuste de stock e historial) y pedidos (cambio de estado, cancelación con motivo) |
| `core/` | Servicios de la API, sesión (`auth.service.ts`), interceptores de token y de errores, guards por rol, carrito y reglas de longitud de texto (`text-length.ts`) |
| `shared/` | Pantalla 403, pipe de importes y pasos del checkout |

## Reglas que la web comparte con la API

- Los largos de texto (motivo de cancelación, dirección y email del checkout) se cuentan en **caracteres** con `charLength` (`core/text-length.ts`), igual que PostgreSQL y la API: un emoji cuenta como 1. Con `.length` de JavaScript contaría 2 y la pantalla dejaría pasar o bloquearía textos de forma distinta a la API.
- Los importes viajan en **centavos** y se muestran con `money.pipe.ts`.

## Pruebas

Esta carpeta **no tiene tests unitarios** (no hay archivos `*.spec.ts`, así que `ng test` no tiene qué correr). Lo visual se comprueba a mano en el navegador y el flujo completo con `python tests/e2e/checklist_e2e.py` desde la raíz (ver [`docs/verificacion.md`](../docs/verificacion.md), secciones 3 y 3.1). La compilación se puede revisar con `npm run build`.
