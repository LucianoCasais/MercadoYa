import { Pipe, PipeTransform } from '@angular/core';

/** Los importes viajan en centavos (long): 480000 -> "$ 4.800" y 99900 -> "$ 999"; con centavos se muestran los dos decimales: 999 -> "$ 9,99". */
@Pipe({ name: 'money' })
export class MoneyPipe implements PipeTransform {
  transform(cents: number): string {
    const decimals = cents % 100 === 0 ? 0 : 2;
    return '$ ' + (cents / 100).toLocaleString('es-AR', { minimumFractionDigits: decimals, maximumFractionDigits: decimals });
  }
}
