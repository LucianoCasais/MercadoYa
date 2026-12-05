import { Routes } from '@angular/router';
import { AdminPage } from './admin.page';

/** Rutas del panel (/admin). Se cargan en forma diferida desde app.routes y ya estan protegidas por roleGuard('admin'). */
export const ADMIN_ROUTES: Routes = [
  {
    path: '',
    component: AdminPage,
    children: [
      { path: '', pathMatch: 'full', redirectTo: 'productos' },
      { path: 'productos', loadComponent: () => import('./products.page').then((m) => m.AdminProductsPage) },
      { path: 'productos/nuevo', loadComponent: () => import('./product-form.page').then((m) => m.ProductFormPage) },
      { path: 'productos/:id/historial', loadComponent: () => import('./stock-history.page').then((m) => m.StockHistoryPage) },
      { path: 'productos/:id', loadComponent: () => import('./product-form.page').then((m) => m.ProductFormPage) },
      // Pedidos: listado, detalle, historial, cambio de estado y cancelacion con motivo.
      { path: 'pedidos', loadComponent: () => import('./orders.page').then((m) => m.AdminOrdersPage) },
    ],
  },
];
