import { HttpErrorResponse } from '@angular/common/http';
import { Component, effect, inject, input, signal } from '@angular/core';
import { RouterLink } from '@angular/router';
import { CartService } from '../core/cart.service';
import { readProblem } from '../core/problem';
import { Product, ProductsApi } from '../core/products.api';
import { MoneyPipe } from '../shared/money.pipe';

/** Detalle de producto: /tienda/producto/:id (publico). El id llega por withComponentInputBinding. */
@Component({
  selector: 'app-product',
  imports: [RouterLink, MoneyPipe],
  templateUrl: './product.page.html',
  styleUrl: './product.page.scss',
})
export class ProductPage {
  private readonly api = inject(ProductsApi);
  protected readonly cart = inject(CartService);

  readonly id = input.required<string>();

  protected readonly product = signal<Product | null>(null);
  protected readonly loading = signal(true);
  protected readonly error = signal('');
  protected readonly notFound = signal(false);
  protected readonly notice = signal('');

  /** Imagenes que no cargaron (ruta inexistente o URL caida): se vuelve al recuadro "Imagen" en lugar del icono roto. */
  protected readonly brokenImages = signal<ReadonlySet<string>>(new Set());

  protected markBroken(url: string): void {
    this.brokenImages.update((s) => new Set(s).add(url));
  }

  constructor() {
    // Se vuelve a cargar si cambia el :id de la ruta sin destruir el componente.
    effect(() => this.load(this.id()));
  }

  protected load(rawId: string): void {
    this.loading.set(true);
    this.error.set('');
    this.notFound.set(false);
    this.notice.set('');
    const id = Number(rawId);
    if (!Number.isInteger(id) || id <= 0) {
      this.notFound.set(true);
      this.loading.set(false);
      return;
    }
    this.api.get(id).subscribe({
      next: (p) => {
        this.product.set(p);
        this.loading.set(false);
      },
      error: (e: HttpErrorResponse) => {
        if (e.status === 404) this.notFound.set(true);
        else this.error.set('No pudimos cargar el producto. ' + readProblem(e).message);
        this.loading.set(false);
      },
    });
  }

  protected add(p: Product): void {
    // Sin sesion tambien se arma el carrito; el login se pide al continuar.
    this.notice.set(this.cart.add(p) ? '' : 'No hay más stock disponible de ' + p.name);
  }
}
