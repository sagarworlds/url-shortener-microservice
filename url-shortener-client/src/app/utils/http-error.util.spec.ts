import { HttpErrorResponse } from '@angular/common/http';
import { getApiErrorMessage, SESSION_EXPIRED_MESSAGE } from './http-error.util';

describe('getApiErrorMessage', () => {
  it('returns session expired message for 401 with empty body', () => {
    const err = new HttpErrorResponse({ status: 401, statusText: 'Unauthorized', error: null });

    expect(getApiErrorMessage(err, 'Fallback error')).toBe(SESSION_EXPIRED_MESSAGE);
  });

  it('returns notFoundMessage for 404 when provided', () => {
    const err = new HttpErrorResponse({ status: 404, statusText: 'Not Found' });

    expect(getApiErrorMessage(err, 'Fallback error', 'Link not found.')).toBe('Link not found.');
  });

  it('prefers detail over title and fallback for non-401 errors', () => {
    const withDetail = new HttpErrorResponse({
      status: 400,
      error: { title: 'Bad Request', detail: 'URL is invalid.' },
    });
    const withTitle = new HttpErrorResponse({
      status: 409,
      error: { title: 'Alias already exists.' },
    });
    const withEmptyBody = new HttpErrorResponse({ status: 500, error: null });

    expect(getApiErrorMessage(withDetail, 'Fallback')).toBe('URL is invalid.');
    expect(getApiErrorMessage(withTitle, 'Fallback')).toBe('Alias already exists.');
    expect(getApiErrorMessage(withEmptyBody, 'Fallback')).toBe('Fallback');
  });
});
