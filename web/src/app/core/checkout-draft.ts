import { Injectable, effect, inject } from '@angular/core';
import { CartService } from './cart.service';
import { DeliveryMethod } from './orders.api';

/** Lo que el cliente cargo en el paso "Datos de entrega y contacto". */
export interface CheckoutDraftData {
  deliveryMethod: DeliveryMethod;
  deliveryAddress: string;
  contactPhone: string;
  contactEmail: string;
}

interface Held {
  userId: string;
  data: CheckoutDraftData;
  /** Pedido que se envio con estos datos (para saber si el seguimiento que se abre es el de esta compra). */
  orderId: string | null;
  /** true cuando el pedido fue rechazado y el carrito se restauro: recien ahi los datos se ofrecen para reintentar. */
  armed: boolean;
}

/**
 * Conserva los datos de entrega de un pedido recien enviado, por si el sistema lo rechaza y el cliente vuelve al carrito a reintentar:
 * no tiene que escribirlos de nuevo. Reglas:
 * - Se ofrecen solo despues de un rechazo (cuando el seguimiento restaura el carrito) y solo al mismo usuario.
 * - Se mantienen mientras el carrito no se vacie: el cliente puede cambiar de productos. Si lo vacia (descarta todo), se descartan.
 * - Se descartan cuando un pedido termina bien (Confirmado, Entregado o Cancelado).
 * - Viven solo en memoria (nunca en localStorage: son datos personales y la computadora puede ser compartida): se pierden al
 *   recargar la pagina.
 */
@Injectable({ providedIn: 'root' })
export class CheckoutDraft {
  private readonly cart = inject(CartService);
  private saved: Held | null = null;

  constructor() {
    // Carrito vaciado despues de un rechazo = el cliente descarto la compra: los datos no se arrastran a otra.
    effect(() => {
      if (this.cart.count() === 0 && this.saved?.armed) this.saved = null;
    });
  }

  /** Guarda los datos del pedido que se esta enviando. */
  hold(userId: string, data: CheckoutDraftData): void {
    this.saved = { userId, data, orderId: null, armed: false };
  }

  /** Registra el pedido creado con los datos guardados. */
  placed(orderId: string): void {
    if (this.saved) this.saved.orderId = orderId;
  }

  /** true si este es el pedido que se acaba de enviar desde esta pestana (y por lo tanto, si se rechaza, hay que restaurar el carrito). */
  wasPlaced(orderId: string): boolean {
    return this.saved?.orderId === orderId;
  }

  /** El pedido fue rechazado y el carrito se restauro: de aca en mas los datos se ofrecen en el checkout. */
  arm(): void {
    if (this.saved) {
      this.saved.armed = true;
      this.saved.orderId = null;   // ya se restauro: abrir de nuevo el seguimiento (boton Atras) no vuelve a cargar productos descartados
    }
  }

  /** Los datos para reintentar, si son de este usuario y hubo un rechazo; si no, null. */
  get(userId: string): CheckoutDraftData | null {
    return this.saved?.armed && this.saved.userId === userId ? this.saved.data : null;
  }

  clear(): void {
    this.saved = null;
  }
}
