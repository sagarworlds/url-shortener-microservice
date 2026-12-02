export const environment = {
  production: true,
  apiBase: '/api',
  auth: {
    issuer: 'http://localhost:8080/realms/shortener',
    clientId: 'shortener-api',
    redirectUri: window.location.origin + '/callback',
    scope: 'openid profile email',
    responseType: 'code',
    requireHttps: false,
    showDebugInformation: false,
  },
};
