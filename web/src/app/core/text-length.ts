/**
 * Largo de un texto en caracteres, igual que lo cuenta PostgreSQL y, por lo tanto, la API (`PgText.Length`).
 * `string.length` de JavaScript cuenta unidades UTF-16: un emoji vale 2. Con `Array.from` vale 1.
 * El atributo `maxlength` del HTML tambien cuenta unidades UTF-16, asi que solo puede ser mas estricto que la API en el maximo, nunca menos.
 */
export const charLength = (text: string): number => Array.from(text).length;
