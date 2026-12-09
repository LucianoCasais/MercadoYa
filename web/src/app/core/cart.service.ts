import { Injectable, computed, effect, inject, signal, untracked } from '@angular/core';
import { AuthService } from './auth.service';

export interface CartLine {
  productId: number;
  name: string;
  priceCents: number;
  quantity: number;
  stock: number;
}

/** Carrito de quien no inicio sesion (es la misma clave que usaba la version anterior). */
const ANON_KEY = 'mercadoya.cart';
const userKey = (userId: string) => `mercadoya.cart.${userId}`;
export const MAX_PER_LINE = 99;

const limitOf = (l: CartLine) => Math.min(l.stock, MAX_PER_LINE);

/** Resultado de actualizar el carrito con el catalogo: si cambio algun precio y que lineas quedaron con otra cantidad (name y cantidad nueva). */
export interface RefreshResult {
  priceChanged: boolean;
  adjusted: { name: string; quantity: number }[];
}

/**
 * Carrito con signals, guardado en localStorage **por usuario**:
 * - sin sesion: clave anonima;
 * - con sesion: clave propia del usuario (`sub`). Al cerrar sesion no se borra, y otro usuario nunca lo ve;
 * - al iniciar sesion como cliente, lo que se habia agregado como anonimo se suma a su carrito. Un administrador no compra: si entra
 *   con un carrito anonimo, ese carrito se queda en la clave anonima (no se traslada a su cuenta, donde quedaria trabado).
 */
@Injectable({ providedIn: 'root' })
export class CartService {
  private readonly auth = inject(AuthService);
  private readonly _lines = signal<CartLine[]>(this.loadFor(this.auth.userId()));

  readonly lines = this._lines.asReadonly();
  readonly count = computed(() => this._lines().reduce((n, l) => n + l.quantity, 0));
  readonly totalCents = computed(() => this._lines().reduce((n, l) => n + l.priceCents * l.quantity, 0));

  constructor() {
    // Si cambia el usuario (login/logout/sesion vencida) se muestra el carrito que le corresponde.
    effect(() => {
      const userId = this.auth.userId();
      untracked(() => this._lines.set(this.loadFor(userId)));
    });
  }

  /** Agrega una unidad. Devuelve false si ya no hay mas stock disponible. */
  add(p: { id: number; name: string; priceCents: number; stock: number }): boolean {
    const current = this._lines().find((l) => l.productId === p.id);
    const limit = Math.min(p.stock, MAX_PER_LINE);
    if ((current?.quantity ?? 0) >= limit) return false;
    this.update((lines) =>
      current
        ? lines.map((l) => (l.productId === p.id ? { ...l, name: p.name, priceCents: p.priceCents, quantity: l.quantity + 1, stock: p.stock } : l))
        : [...lines, { productId: p.id, name: p.name, priceCents: p.priceCents, quantity: 1, stock: p.stock }],
    );
    return true;
  }

  /**
   * Actualiza precio, nombre y stock de las lineas con lo que hoy tiene el catalogo (el carrito guarda el precio de cuando se agrego el
   * producto y puede haber cambiado). Si el stock bajo por debajo de la cantidad, la cantidad se ajusta.
   * Devuelve si algun precio cambio y que lineas cambiaron de cantidad, para avisarle al cliente: no se cambia nada sin que lo sepa.
   */
  refreshPrices(current: { id: number; name: string; priceCents: number; stock: number }[]): RefreshResult {
    let priceChanged = false;
    const adjusted: { name: string; quantity: number }[] = [];
    this.update((lines) =>
      lines.map((l) => {
        const p = current.find((c) => c.id === l.productId);
        if (!p) return l;
        if (p.priceCents !== l.priceCents) priceChanged = true;
        const next = { ...l, name: p.name, priceCents: p.priceCents, stock: p.stock };
        // Sin stock no se ajusta (quedaria en 0): la linea sigue igual y la compra se rechaza con su aviso de falta de stock.
        const limit = limitOf(next);
        const quantity = limit < 1 ? l.quantity : Math.min(l.quantity, limit);
        if (quantity !== l.quantity) adjusted.push({ name: p.name, quantity });
        return { ...next, quantity };
      }),
    );
    return { priceChanged, adjusted };
  }

  increase(productId: number): boolean {
    const line = this._lines().find((l) => l.productId === productId);
    if (!line || line.quantity >= limitOf(line)) return false;
    this.update((lines) => lines.map((l) => (l.productId === productId ? { ...l, quantity: l.quantity + 1 } : l)));
    return true;
  }

  decrease(productId: number): void {
    this.update((lines) =>
      lines.flatMap((l) => (l.productId !== productId ? [l] : l.quantity > 1 ? [{ ...l, quantity: l.quantity - 1 }] : [])),
    );
  }

  remove(productId: number): void {
    this.update((lines) => lines.filter((l) => l.productId !== productId));
  }

  clear(): void {
    this.update(() => []);
  }

  /**
   * Vuelve a cargar las lineas de un pedido que termino Rechazado (el carrito se vacia al aceptarse el pedido, antes de que el worker
   * lo resuelva). Solo agrega los productos que no esten ya en el carrito. El stock se toma de la cantidad pedida: se actualiza
   * apenas el usuario vuelve a agregar el producto desde el catalogo.
   */
  restore(items: { productId: number; productName: string; unitPriceCents: number; quantity: number }[]): void {
    this.update((lines) => [
      ...lines,
      ...items
        .filter((i) => !lines.some((l) => l.productId === i.productId))
        .map((i) => ({ productId: i.productId, name: i.productName, priceCents: i.unitPriceCents, quantity: i.quantity, stock: i.quantity })),
    ]);
  }

  quantityOf(productId: number): number {
    return this._lines().find((l) => l.productId === productId)?.quantity ?? 0;
  }

  private update(fn: (lines: CartLine[]) => CartLine[]): void {
    this._lines.update(fn);
    this.write(this.keyFor(this.auth.userId()), this._lines());
  }

  private keyFor(userId: string): string {
    return userId ? userKey(userId) : ANON_KEY;
  }

  /** Carrito de ese usuario; si es cliente, absorbe (y borra) el carrito anonimo pendiente. */
  private loadFor(userId: string): CartLine[] {
    if (!userId) return this.read(ANON_KEY);
    const mine = this.read(userKey(userId));
    if (!this.auth.isCliente()) return mine;
    const anon = this.read(ANON_KEY);
    if (!anon.length) return mine;
    const merged = [...mine];
    for (const a of anon) {
      const i = merged.findIndex((l) => l.productId === a.productId);
      if (i < 0) merged.push(a);
      else merged[i] = { ...merged[i], quantity: Math.min(merged[i].quantity + a.quantity, limitOf(a)), stock: a.stock };
    }
    this.write(userKey(userId), merged);
    try {
      localStorage.removeItem(ANON_KEY);
    } catch {
      /* sin almacenamiento */
    }
    return merged;
  }

  private write(key: string, lines: CartLine[]): void {
    try {
      localStorage.setItem(key, JSON.stringify(lines));
    } catch {
      /* sin almacenamiento: el carrito vive solo en memoria */
    }
  }

  private read(key: string): CartLine[] {
    try {
      const raw = JSON.parse(localStorage.getItem(key) ?? '[]');
      return Array.isArray(raw) ? raw.filter((l) => l?.productId > 0 && l?.quantity > 0) : [];
    } catch {
      return [];
    }
  }
}
