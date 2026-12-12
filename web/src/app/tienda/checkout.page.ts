import { HttpErrorResponse } from '@angular/common/http';
import { Component, ElementRef, inject, signal } from '@angular/core';
import { catchError, forkJoin, of } from 'rxjs';
import { AbstractControl, NonNullableFormBuilder, ReactiveFormsModule, ValidationErrors } from '@angular/forms';
import { Router, RouterLink } from '@angular/router';
import { AuthService } from '../core/auth.service';
import { CartService } from '../core/cart.service';
import { CheckoutDraft } from '../core/checkout-draft';
import { DELIVERY_LIMITS, DeliveryMethod, OrdersApi, deliveryLabel } from '../core/orders.api';
import { Product, ProductsApi } from '../core/products.api';
import { charLength } from '../core/text-length';
import { CheckoutSteps } from '../shared/checkout-steps';
import { MoneyPipe } from '../shared/money.pipe';

/** Una clave por intento de compra (crypto.randomUUID solo existe en contextos seguros: https o localhost). */
const newKey = () => (globalThis.crypto?.randomUUID?.() ?? `k-${Date.now()}-${Math.random().toString(36).slice(2)}`);

const INVALID_FORM_MSG = 'Revisá los campos marcados en rojo: faltan datos o hay datos inválidos.';
const PHONE_CHARS = /^\+?[0-9 ()-]+$/;
const EMAIL_SHAPE = /^[^@\s]+@[^@\s]+\.[^@\s]+$/;

/** Telefono: digitos, espacios, guiones, parentesis y un + inicial; de 8 a 15 digitos (igual que la API). */
const phoneValidator = (c: AbstractControl<string>): ValidationErrors | null => {
  const v = c.value?.trim() ?? '';
  if (!v) return { required: true };
  const digits = (v.match(/[0-9]/g) ?? []).length;
  const ok = v.length <= DELIVERY_LIMITS.phoneMax && PHONE_CHARS.test(v) && digits >= DELIVERY_LIMITS.phoneDigitsMin && digits <= DELIVERY_LIMITS.phoneDigitsMax;
  return ok ? null : { phone: true };
};

/** Email: algo@dominio.ext, sin espacios (igual que la API). */
const emailValidator = (c: AbstractControl<string>): ValidationErrors | null => {
  const v = c.value?.trim() ?? '';
  if (!v) return { required: true };
  return charLength(v) <= DELIVERY_LIMITS.emailMax && EMAIL_SHAPE.test(v) ? null : { email: true };
};

/** Direccion: obligatoria solo si la entrega es a domicilio (de 5 a 200 caracteres). */
const addressValidator = (c: AbstractControl<string>): ValidationErrors | null => {
  if (c.parent?.get('deliveryMethod')?.value !== 'Envio') return null;
  const v = c.value?.trim() ?? '';
  if (!v) return { required: true };
  const n = charLength(v);   // en caracteres, como la API: 3 emojis son 3, no 6
  return n >= DELIVERY_LIMITS.addressMin && n <= DELIVERY_LIMITS.addressMax ? null : { address: true };
};

/** Checkout, pasos 2 a 4: datos de entrega y contacto, pago simulado y confirmacion. El paso 1 es el carrito y el 5 el seguimiento (/tienda/pedido/:id). */
@Component({
  selector: 'app-checkout',
  imports: [RouterLink, ReactiveFormsModule, CheckoutSteps, MoneyPipe],
  templateUrl: './checkout.page.html',
  styleUrl: './checkout.page.scss',
})
export class CheckoutPage {
  protected readonly cart = inject(CartService);
  protected readonly auth = inject(AuthService);
  private readonly api = inject(OrdersApi);
  private readonly products = inject(ProductsApi);
  private readonly router = inject(Router);
  private readonly fb = inject(NonNullableFormBuilder);
  private readonly draft = inject(CheckoutDraft);
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);

  protected readonly limits = DELIVERY_LIMITS;
  protected readonly label = deliveryLabel;

  /**
   * Datos de entrega y contacto (todos obligatorios salvo la direccion cuando se retira en el local). Se completan con lo que el cliente
   * ya habia cargado si volvio de un pedido rechazado; si no, el email se propone desde su cuenta (puede cambiarlo).
   */
  protected readonly form = this.fb.group({
    deliveryMethod: this.fb.control<DeliveryMethod>('Retiro'),
    deliveryAddress: ['', [addressValidator]],
    contactPhone: ['', [phoneValidator]],
    contactEmail: ['', [emailValidator]],
  });

  constructor() {
    const saved = this.draft.get(this.auth.userId());
    const proposed = this.auth.email();
    this.form.patchValue(saved ?? { contactEmail: EMAIL_SHAPE.test(proposed) ? proposed : '' });
    if (this.cart.count()) this.refreshPrices(false);   // los precios del carrito pueden estar viejos: se actualizan antes de confirmar
    // La direccion solo se exige con Envio: al cambiar la forma de entrega se vuelve a validar.
    this.form.controls.deliveryMethod.valueChanges.subscribe(() => this.form.controls.deliveryAddress.updateValueAndValidity());
    this.form.valueChanges.subscribe(() => {
      if (this.form.valid && this.error() === INVALID_FORM_MSG) this.error.set('');   // ya corrigio todo: el aviso sobra
    });
  }

  /** Marca los campos con error, avisa junto al boton y lleva el cursor al primero (en una pantalla alta el error podria quedar fuera de vista). */
  private showFormErrors(): void {
    this.form.markAllAsTouched();
    this.error.set(INVALID_FORM_MSG);
    const first = (['deliveryAddress', 'contactPhone', 'contactEmail'] as const).find((n) => this.form.controls[n].invalid);
    if (first) this.host.nativeElement.querySelector<HTMLElement>(`#${first}`)?.focus();
  }

  protected get isShipping(): boolean {
    return this.form.controls.deliveryMethod.value === 'Envio';
  }

  protected invalid(name: 'deliveryAddress' | 'contactPhone' | 'contactEmail'): boolean {
    const c = this.form.controls[name];
    return c.invalid && (c.touched || c.dirty);
  }

  /** Mensaje de error de un campo (vacio si esta bien o todavia no se toco). */
  protected msg(name: 'deliveryAddress' | 'contactPhone' | 'contactEmail'): string {
    if (!this.invalid(name)) return '';
    const e = this.form.controls[name].errors ?? {};
    switch (name) {
      case 'deliveryAddress':
        return e['required'] ? 'Indicá la dirección de entrega.' : `La dirección debe tener entre ${DELIVERY_LIMITS.addressMin} y ${DELIVERY_LIMITS.addressMax} caracteres.`;
      case 'contactPhone':
        return e['required']
          ? 'Indicá un teléfono de contacto.'
          : `Ingresá un teléfono válido: de ${DELIVERY_LIMITS.phoneDigitsMin} a ${DELIVERY_LIMITS.phoneDigitsMax} dígitos (se admiten espacios, guiones, paréntesis y un + inicial).`;
      case 'contactEmail':
        return e['required'] ? 'Indicá un email de contacto.' : 'Ingresá un email válido, por ejemplo nombre@dominio.com.';
    }
  }

  /** El checkout empieza en el paso 2: el paso 1 es el carrito (/tienda/carrito). */
  protected readonly step = signal(2);
  protected readonly sending = signal(false);
  protected readonly error = signal('');

  /**
   * Si el POST se repite con esta misma clave (doble clic, reintento tras un corte de red) la API devuelve el mismo pedido.
   * Se renueva cuando la API dejo claro que ese intento termino (503: el pedido quedo Rechazado; 409: la clave ya era de otro
   * pedido): reintentar con la misma clave devolveria siempre aquel resultado y la compra nunca se podria rehacer.
   */
  private idempotencyKey = newKey();

  protected go(delta: number): void {
    this.error.set('');
    // No se avanza del paso 2 con datos de entrega o contacto incompletos: se marcan los campos con error.
    if (delta > 0 && this.step() === 2 && this.form.invalid) {
      this.showFormErrors();
      return;
    }
    this.step.update((s) => Math.min(4, Math.max(2, s + delta)));
  }

  protected confirm(): void {
    if (this.sending() || !this.cart.count()) return;
    if (this.form.invalid) {
      this.step.set(2);
      this.showFormErrors();
      return;
    }
    this.sending.set(true);
    this.error.set('');
    const items = this.cart.lines().map((l) => ({ productId: l.productId, quantity: l.quantity }));
    const v = this.form.getRawValue();
    const delivery = {
      deliveryMethod: v.deliveryMethod,
      deliveryAddress: v.deliveryMethod === 'Envio' ? v.deliveryAddress.trim() : null,
      contactPhone: v.contactPhone.trim(),
      contactEmail: v.contactEmail.trim(),
    };
    // Se guardan por si el pedido es rechazado y el cliente reintenta (ver CheckoutDraft).
    this.draft.hold(this.auth.userId(), { ...delivery, deliveryAddress: v.deliveryAddress.trim() });
    this.api.create(items, delivery, this.idempotencyKey, this.cart.totalCents()).subscribe({
      next: (order) => {
        // Si el pedido fue rechazado el carrito se conserva; si no, ya se compro. Los datos de entrega se guardan mientras el pedido siga
        // Pendiente (la API responde 202 y el rechazo, si llega, se ve despues en el seguimiento): los descarta la pagina del pedido
        // cuando queda Confirmado, o aca si la respuesta ya es final.
        if (order.status !== 'Rechazado') this.cart.clear();
        this.draft.placed(order.id);
        if (order.status !== 'Pendiente' && order.status !== 'Rechazado') this.draft.clear();
        void this.router.navigate(['/tienda/pedido', order.id]);
      },
      error: (e: HttpErrorResponse) => {
        if (e.status === 409 && e.error?.code === 'PriceChanged') {
          // No se creo ningun pedido (la clave sigue libre): se muestran los precios de hoy y el cliente confirma de nuevo.
          this.refreshPrices(true);
          return;
        }
        if (e.status === 503 || e.status === 409) this.idempotencyKey = newKey();
        this.error.set(this.message(e));
        this.sending.set(false);
      },
    });
  }

  /** Trae los precios de hoy de los productos del carrito (el carrito guarda los de cuando se agregaron) y actualiza los totales. */
  private refreshPrices(afterConflict: boolean): void {
    const ids = this.cart.lines().map((l) => l.productId);
    if (!ids.length) { this.sending.set(false); return; }
    forkJoin(ids.map((id) => this.products.get(id).pipe(catchError(() => of(null))))).subscribe((found) => {
      const { priceChanged, adjusted } = this.cart.refreshPrices(found.filter((p): p is Product => p !== null));
      const notices = adjusted.map((a) =>
        a.quantity === 1 ? `Queda 1 unidad de "${a.name}": ajustamos la cantidad.` : `Quedan ${a.quantity} unidades de "${a.name}": ajustamos la cantidad.`,
      );
      if (priceChanged || afterConflict) notices.push('Los precios cambiaron desde que armaste el pedido. Revisá el total actualizado.');
      if (notices.length) this.error.set(`${notices.join(' ')} Confirmá de nuevo.`);
      this.sending.set(false);
    });
  }

  private message(e: HttpErrorResponse): string {
    if (e.status === 0) return 'No pudimos conectar con el servidor. Revisá que la API esté levantada.';
    if (e.status === 400) return e.error?.detail ?? 'El pedido no es válido.';
    if (e.status === 401 || e.status === 403) return 'Tu sesión venció o no tenés permiso para comprar. Volvé a iniciar sesión.';
    if (e.status === 409) return 'Este pedido ya se había intentado con otro contenido. Volvé a confirmar para hacerlo de nuevo.';
    if (e.status === 503) return e.error?.detail ?? 'No pudimos enviar el pedido a procesar. Probá de nuevo en unos minutos.';
    return 'Ocurrió un error inesperado. Probá de nuevo en unos minutos.';
  }
}
