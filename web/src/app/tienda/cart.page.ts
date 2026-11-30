import { Component, inject, signal } from '@angular/core';
import { Router, RouterLink } from '@angular/router';
import { AuthService } from '../core/auth.service';
import { CartService } from '../core/cart.service';
import { CheckoutSteps } from '../shared/checkout-steps';
import { MoneyPipe } from '../shared/money.pipe';

@Component({
  selector: 'app-cart',
  imports: [RouterLink, CheckoutSteps, MoneyPipe],
  templateUrl: './cart.page.html',
  styleUrl: './cart.page.scss',
})
export class CartPage {
  protected readonly cart = inject(CartService);
  protected readonly auth = inject(AuthService);
  private readonly router = inject(Router);
  protected readonly notice = signal('');

  protected inc(id: number): void {
    this.notice.set(this.cart.increase(id) ? '' : 'No hay más stock disponible.');
  }

  /** Paso 1 (este carrito) -> 2 del checkout: pide sesion y rol cliente (el guard de la ruta lo resuelve). */
  protected next(): void {
    void this.router.navigateByUrl('/tienda/checkout');
  }
}
