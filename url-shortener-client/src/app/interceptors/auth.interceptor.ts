import { HttpErrorResponse, HttpInterceptorFn } from '@angular/common/http';
import { inject } from '@angular/core';
import { catchError, throwError } from 'rxjs';
import { environment } from '../../environments/environment';
import { AuthService } from '../services/auth.service';

/**
 * Returns true when the request URL targets the configured API base
 * (e.g. `/api/...`), excluding third-party URLs such as the OIDC provider.
 */
export function isApiRequest(url: string, apiBase: string = environment.apiBase): boolean {
  const normalizedBase = apiBase.replace(/\/+$/, '');
  if (!normalizedBase) {
    return false;
  }

  return (
    url === normalizedBase ||
    url.startsWith(`${normalizedBase}/`) ||
    url.startsWith(`${normalizedBase}?`)
  );
}

/**
 * Attaches a valid Bearer access token to API requests and recovers from
 * expired/missing tokens or HTTP 401 responses by clearing the stale session
 * and redirecting to `/login`.
 */
export const authInterceptor: HttpInterceptorFn = (req, next) => {
  if (!isApiRequest(req.url)) {
    return next(req);
  }

  const auth = inject(AuthService);
  const token = auth.accessToken?.trim();

  if (!auth.isLoggedIn || !token) {
    auth.logout();
    return throwError(
      () =>
        new HttpErrorResponse({
          status: 401,
          statusText: 'Unauthorized',
          url: req.url,
        }),
    );
  }

  const authenticatedReq = req.clone({
    setHeaders: {
      Authorization: `Bearer ${token}`,
    },
  });

  return next(authenticatedReq).pipe(
    catchError((err: unknown) => {
      if (err instanceof HttpErrorResponse && err.status === 401) {
        auth.logout();
      }
      return throwError(() => err);
    }),
  );
};
