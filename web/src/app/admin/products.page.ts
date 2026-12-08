import { HttpErrorResponse } from '@angular/common/http';
import { Component, DestroyRef, OnInit, inject, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { FormsModule } from '@angular/forms';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { BehaviorSubject, catchError, combineLatest, of, switchMap } from 'rxjs';
import { AdminProduct, AdminProductsApi, PRODUCT_LIMITS } from '../core/admin-products.api';
import { Paged } from '../core/products.api';
import { problemText } from '../core/problem';
import { MoneyPipe } from '../shared/money.pipe';
import { ProductListState } from './product-list-state';

/** 1 unidad, 2 unidades. */
const units = (n: number): string => `${n} ${n === 1 ? 'unidad' : 'unidades'}`;

/** Admin · Productos: listado (incluye inactivos), busqueda, ajuste de stock, baja logica y reactivacion. */
@Component({
  selector: 'app-admin-products',
  imports: [FormsModule, RouterLink, MoneyPipe],
  templateUrl: './products.page.html',
  styleUrl: './products.page.scss',
})
export class AdminProductsPage implements OnInit {
  private readonly api = inject(AdminProductsApi);
  private readonly route = inject(ActivatedRoute);
  private readonly router = inject(Router);
  private readonly destroyRef = inject(DestroyRef);
  private readonly list = inject(ProductListState);

  protected readonly limits = PRODUCT_LIMITS;
  /** Texto del buscador. La URL (?q=) es la fuente de verdad; esto es solo lo que se esta escribiendo. */
  protected search = '';
  protected readonly page = signal(1);
  protected readonly result = signal<Paged<AdminProduct> | null>(null);
  protected readonly categoryPath = signal(new Map<number, string>());
  protected readonly loading = signal(true);
  protected readonly error = signal('');
  /** Mensaje de la ultima accion (exito o error), visible arriba de la tabla. */
  protected readonly notice = signal<{ ok: boolean; text: string } | null>(null);
  /** Producto con una accion en curso (deshabilita sus botones). */
  protected readonly busyId = signal<number | null>(null);

  /** Ajuste de stock abierto (una fila a la vez). */
  protected readonly adjustingId = signal<number | null>(null);
  protected delta: number | null = null;
  protected readonly deltaError = signal('');

  /** Busqueda que esta en la URL: permite distinguir si la cambio esta pantalla o algo de afuera (el menu, volver atras). */
  private pushed = '';
  private readonly retry$ = new BehaviorSubject(0);
  private timer?: ReturnType<typeof setTimeout>;

  constructor() {
    this.destroyRef.onDestroy(() => clearTimeout(this.timer));
  }

  ngOnInit(): void {
    if (this.list.notice) this.notice.set({ ok: true, text: this.list.notice });
    this.list.notice = '';
    this.api.categories().subscribe({
      next: (cats) => this.categoryPath.set(new Map(cats.map((c) => [c.id, c.path]))),
      error: () => {
        /* sin categorias se muestra el id: no bloquea el panel */
      },
    });
    // La busqueda y la pagina viven en la URL (?q=&page=), como en la tienda: buscar, paginar o tocar "Productos" en el menu solo la
    // cambian, y aca se vuelve a pedir el listado (switchMap descarta la respuesta anterior, que puede llegar despues que la nueva).
    combineLatest([this.route.queryParamMap, this.retry$])
      .pipe(
        switchMap(([qp]) => {
          const q = qp.get('q') ?? '';
          const page = Number(qp.get('page'));
          if (q !== this.pushed) this.search = this.pushed = q;
          this.page.set(Number.isInteger(page) && page > 0 ? page : 1);
          this.list.params.set({ q: qp.get('q'), page: qp.get('page') });
          this.loading.set(true);
          this.error.set('');
          return this.api.list(q, this.page()).pipe(
            catchError((e: HttpErrorResponse) => {
              this.error.set(problemText(e));
              return of(null);
            }),
          );
        }),
        takeUntilDestroyed(this.destroyRef),
      )
      .subscribe((r) => {
        // Si se borro el ultimo de la pagina (o la URL traia una pagina que ya no existe) se vuelve a la ultima valida.
        const last = r ? Math.max(1, Math.ceil(r.total / r.pageSize)) : this.page();
        if (this.page() > last) {
          this.show(last);
          return;
        }
        this.result.set(r);
        this.loading.set(false);
      });
  }

  protected get pages(): number {
    const r = this.result();
    return r ? Math.max(1, Math.ceil(r.total / r.pageSize)) : 1;
  }

  protected onSearch(): void {
    clearTimeout(this.timer);
    this.timer = setTimeout(() => this.show(1), 300);
  }

  protected go(delta: number): void {
    this.show(this.page() + delta);
  }

  /** Pone la busqueda y la pagina en la URL (sin sumar una entrada al historial del navegador por cada letra). */
  private show(page: number): void {
    this.pushed = this.search.trim();
    void this.router.navigate([], {
      relativeTo: this.route,
      queryParams: { q: this.pushed || null, page: page > 1 ? page : null },
      replaceUrl: true,
    });
  }

  /** Reintentar despues de un error: vuelve a pedir el mismo listado. */
  protected load(): void {
    this.retry$.next(this.retry$.value + 1);
  }

  // ---- Ajuste de stock ----

  protected openAdjust(p: AdminProduct): void {
    this.adjustingId.set(this.adjustingId() === p.id ? null : p.id);
    this.delta = null;
    this.deltaError.set('');
  }

  /** Misma regla que la API: entero distinto de 0, hasta 100.000 unidades y sin dejar el stock en negativo. */
  protected validateDelta(p: AdminProduct): string {
    const d = this.delta;
    if (d === null || !Number.isInteger(d) || d === 0) return 'Ingresá un número entero distinto de 0 (negativo para descontar).';
    if (Math.abs(d) > PRODUCT_LIMITS.maxStock) return `El ajuste puede ser de hasta ${PRODUCT_LIMITS.maxStock.toLocaleString('es-AR')} unidades.`;
    if (p.stock + d < 0) return `No podés descontar más de ${units(p.stock)}.`;
    return '';
  }

  protected applyAdjust(p: AdminProduct): void {
    const err = this.validateDelta(p);
    this.deltaError.set(err);
    if (err) return;
    const delta = this.delta!;
    this.busyId.set(p.id);
    this.api.adjustStock(p.id, delta).subscribe({
      next: (r) => {
        this.patch(p.id, { stock: r.stock });
        this.adjustingId.set(null);
        this.busyId.set(null);
        this.notice.set({ ok: true, text: `Stock de "${p.name}" actualizado: ${units(r.stock)} (${delta > 0 ? '+' : ''}${delta}).` });
      },
      error: (e: HttpErrorResponse) => {
        this.busyId.set(null);
        // 409: entre que se cargo la tabla y el ajuste hubo ventas; se muestra el error y se recarga el stock real.
        this.deltaError.set(problemText(e));
        if (e.status === 409) this.refresh(p.id);
      },
    });
  }

  // ---- Baja logica y reactivacion ----

  protected deactivate(p: AdminProduct): void {
    if (!confirm(`¿Dar de baja "${p.name}"? Deja de mostrarse en la tienda; los pedidos existentes no se modifican.`)) return;
    this.busyId.set(p.id);
    this.api.deactivate(p.id).subscribe({
      next: () => {
        this.patch(p.id, { active: false });
        this.refresh(p.id);   // la baja cambia la version del producto: sin releerlo, "Reactivar" recibiria 409
        this.busyId.set(null);
        this.notice.set({ ok: true, text: `"${p.name}" quedó inactivo.` });
      },
      error: (e: HttpErrorResponse) => this.fail(e),
    });
  }

  protected reactivate(p: AdminProduct): void {
    this.busyId.set(p.id);
    const { name, description, priceCents, categoryId, imageUrl, version } = p;
    this.api.update(p.id, { name, description, priceCents, categoryId, imageUrl, active: true, version }).subscribe({
      next: (updated) => {
        this.patch(p.id, updated);
        this.busyId.set(null);
        this.notice.set({ ok: true, text: `"${p.name}" vuelve a estar a la venta.` });
      },
      error: (e: HttpErrorResponse) => {
        this.fail(e);
        // 409: otro admin cambio el producto desde que se cargo la tabla; se muestra como esta ahora.
        if (e.status === 409) this.refresh(p.id);
      },
    });
  }

  private fail(e: HttpErrorResponse): void {
    this.busyId.set(null);
    this.notice.set({ ok: false, text: problemText(e) });
  }

  /** Vuelve a leer un producto (por ejemplo, despues de un 409 de stock). */
  private refresh(id: number): void {
    this.api.get(id).subscribe({ next: (p) => this.patch(id, p), error: () => undefined });
  }

  private patch(id: number, changes: Partial<AdminProduct>): void {
    this.result.update((r) => (r ? { ...r, items: r.items.map((x) => (x.id === id ? { ...x, ...changes } : x)) } : r));
  }
}
