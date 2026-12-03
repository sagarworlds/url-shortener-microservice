import { HttpErrorResponse } from '@angular/common/http';

export const SESSION_EXPIRED_MESSAGE = 'Your session has expired. Please sign in again.';

interface ApiErrorPayload {
  detail?: string;
  title?: string;
}

/**
 * Extracts a user-facing error message from an API error response, handling
 * 401 session expiration and optional 404 not-found messaging consistently.
 */
export function getApiErrorMessage(
  err: unknown,
  fallback: string,
  notFoundMessage?: string,
): string {
  const status = getErrorStatus(err);
  if (status === 401) {
    return SESSION_EXPIRED_MESSAGE;
  }
  if (status === 404 && notFoundMessage) {
    return notFoundMessage;
  }

  const payload = getErrorPayload(err);
  return payload?.detail || payload?.title || fallback;
}

function getErrorStatus(err: unknown): number | undefined {
  if (err instanceof HttpErrorResponse) {
    return err.status;
  }
  if (typeof err === 'object' && err !== null && 'status' in err) {
    const status = (err as { status: unknown }).status;
    return typeof status === 'number' ? status : undefined;
  }
  return undefined;
}

function getErrorPayload(err: unknown): ApiErrorPayload | null {
  if (typeof err === 'object' && err !== null && 'error' in err) {
    const error = (err as { error: unknown }).error;
    if (typeof error === 'object' && error !== null) {
      return error as ApiErrorPayload;
    }
  }
  return null;
}
