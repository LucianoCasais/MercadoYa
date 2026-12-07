import { HttpClient } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable } from 'rxjs';
import { CONFIG } from './config';

export type OrderStatus = 'Pendiente' | 'Confirmado' | 'Rechazado' | 'Entregado' | 'Cancelado';

export interface OrderLine {
  productId: number;
  productName: string;
  unitPriceCents: number;
  quantity: number;
}

export type DeliveryMethod = 'Retiro' | 'Envio';

/** Texto de la forma de entrega para mostrar al usuario. */
export const deliveryLabel = (m: DeliveryMethod | string): string => (m === 'Envio' ? 'Envío a domicilio' : 'Retiro en el local');

/**
 * Limites y formatos de los datos de entrega y contacto: los mismos que valida la API (DeliveryInfo) y los CHECK de la tabla de pedidos.
 * Si la web dejara pasar algo que la API rechaza, el usuario veria un error recien al confirmar la compra.
 */
export const DELIVERY_LIMITS = { addressMin: 5, addressMax: 200, phoneMax: 30, phoneDigitsMin: 8, phoneDigitsMax: 15, emailMax: 150 } as const;

/** Datos de entrega y contacto que se envian al crear el pedido. `deliveryAddress` solo se manda con Envio. */
export interface DeliveryData {
  deliveryMethod: DeliveryMethod;
  deliveryAddress: string | null;
  contactPhone: string;
  contactEmail: string;
}

export interface Order {
  id: string;
  status: OrderStatus;
  reason: string | null;
  totalCents: number;
  createdAt: string;
  items: OrderLine[];
  buyerName: string;
  deliveryMethod: DeliveryMethod;
  deliveryAddress: string | null;
  contactPhone: string;
  contactEmail: string;
}

@Injectable({ providedIn: 'root' })
export class OrdersApi {
  private readonly http = inject(HttpClient);

  /**
   * Crea el pedido. La misma Idempotency-Key devuelve el mismo pedido (no se duplica ante un doble clic o un reintento).
   * expectedTotalCents es el total que el cliente tiene en pantalla: si los precios cambiaron la API responde 409 (code PriceChanged)
   * en vez de cobrar otra cosa.
   */
  create(items: { productId: number; quantity: number }[], delivery: DeliveryData, idempotencyKey: string, expectedTotalCents?: number): Observable<Order> {
    const body = { items, ...delivery, deliveryAddress: delivery.deliveryMethod === 'Envio' ? delivery.deliveryAddress : null, expectedTotalCents };
    return this.http.post<Order>(`${CONFIG.apiUrl}/api/v1/orders`, body, { headers: { 'Idempotency-Key': idempotencyKey } });
  }

  /** Pedido propio. La API responde 404 si no existe o es de otro usuario. */
  get(id: string): Observable<Order> {
    return this.http.get<Order>(`${CONFIG.apiUrl}/api/v1/orders/${encodeURIComponent(id)}`);
  }
}
