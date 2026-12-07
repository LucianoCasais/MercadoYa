import { DatePipe } from '@angular/common';
import { HttpErrorResponse } from '@angular/common/http';
import { Component, OnInit, inject, input, signal } from '@angular/core';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { AdminProductsApi, StockHistory, StockMovement, StockReason } from '../core/admin-products.api';
import { readProblem } from '../core/problem';
import { ProductListState } from './product-list-state';

/** Como se lee cada motivo en el panel. */
const REASONS: Record<StockReason, string> = {
  Inicial: 'Stock inicial',
  Ajuste: 'Ajuste manual',
  Venta: 'Venta',
  Liberacion: 'Devolución (pedido rechazado o vencido)',
  Cancelacion: 'Devolución (pedido cancelado)',
};

/**
 * Admin · Historial de stock de un producto (/admin/productos/:id/historial): cada movimiento con su fecha, motivo, cantidad,
 * el stock que quedo, quien lo hizo y el pedido que lo origino. Los mas nuevos primero; la pagina queda en la URL.
 */
@Component({
  selector: 'app-stock-history',
  imports: [RouterLink, DatePipe],
  templateUrl: './stock-history.page.html',
  styleUrl: './stock-history.page.scss',
})
export class StockHistoryPage implements OnInit {
  private readonly api = inject(AdminProductsApi);
  private readonly route = inject(ActivatedRoute);
  private readonly router = inject(Router);
  protected readonly list = inject(ProductListState);

  /** Viene de la ruta :id. */
  readonly id = input.required<string>();

  protected readonly page = signal(1);
  protected readonly history = signal<StockHistory | null>(null);
  protected readonly loading = signal(true);
  protected readonly error = signal('');
  protected readonly notFound = signal(false);

  ngOnInit(): void {
    const page = Number(this.route.snapshot.queryParamMap.get('page'));
    this.page.set(Number.isInteger(page) && page > 0 ? page : 1);
    this.load();
  }

  protected get pages(): number {
    const h = this.history();
    return h ? Math.max(1, Math.ceil(h.total / h.pageSize)) : 1;
  }

  protected go(delta: number): void {
    this.page.update((p) => p + delta);
    this.load();
  }

  protected load(): void {
    this.loading.set(true);
    this.error.set('');
    void this.router.navigate([], { relativeTo: this.route, queryParams: { page: this.page() > 1 ? this.page() : null }, replaceUrl: true });
    this.api.stockHistory(Number(this.id()), this.page()).subscribe({
      next: (h) => {
        // Una URL con una pagina que ya no existe vuelve a la ultima valida.
        const last = Math.max(1, Math.ceil(h.total / h.pageSize));
        if (this.page() > last) {
          this.page.set(last);
          this.load();
          return;
        }
        this.history.set(h);
        this.loading.set(false);
      },
      error: (e: HttpErrorResponse) => {
        const problem = readProblem(e);
        this.notFound.set(problem.kind === 'notFound');
        this.error.set(problem.message);
        this.loading.set(false);
      },
    });
  }

  protected reason(m: StockMovement): string {
    return REASONS[m.reason] ?? m.reason;
  }

  /** +5 / −3 (con el signo menos tipografico). */
  protected signed(delta: number): string {
    return delta > 0 ? `+${delta}` : `−${Math.abs(delta)}`;
  }
}
