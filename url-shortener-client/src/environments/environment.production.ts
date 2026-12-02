export const environment = {
  production: true,
  apiBase: '/api',
  auth: {
    issuer: 'http://localhost:8080/realms/shortener',
    clientId: 'shortener-api',
    scope: 'openid profile email',
    requireHttps: false,
    showDebugInformation: false,
    oidc: false,
  },
};
