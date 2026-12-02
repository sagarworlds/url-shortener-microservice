export const environment = {
  production: false,
  apiBase: '/api',
  auth: {
    issuer: 'http://localhost:8080/realms/shortener',
    clientId: 'shortener-api',
    scope: 'openid profile email',
    requireHttps: false,
    showDebugInformation: true,
    // Using Resource Owner Password Credentials (password grant)
    // No redirectUri / responseType needed
    oidc: false,
  },
};
