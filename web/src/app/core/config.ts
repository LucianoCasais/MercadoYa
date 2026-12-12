/** Direcciones que usa el navegador: las mismas en desarrollo y en Docker, que publica esos puertos. Para otro dominio hay que cambiarlas y reconstruir la web. */
export const CONFIG = {
  apiUrl: 'http://localhost:5001',
  keycloak: { url: 'http://localhost:8081', realm: 'mercadoya', clientId: 'web' },
};
