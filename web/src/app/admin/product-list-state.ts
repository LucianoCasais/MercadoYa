import { Injectable, signal } from '@angular/core';
import { Params } from '@angular/router';

/**
 * Lo que el listado de productos del panel comparte con el formulario y el historial, para volver a el como estaba.
 * Vive en memoria: al recargar la pagina se empieza de cero.
 */
@Injectable({ providedIn: 'root' })
export class ProductListState {
  /** Busqueda y pagina (?q=&page=) del ultimo listado que se vio. Las usan los enlaces de vuelta. */
  readonly params = signal<Params>({});

  /** Aviso que deja el formulario al guardar. El listado lo muestra una sola vez (no vuelve al recargar ni al ir hacia atras). */
  notice = '';
}
