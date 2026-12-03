import { HttpErrorResponse } from '@angular/common/http';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { Subject, of, throwError } from 'rxjs';
import { vi } from 'vitest';
import { MyLinksComponent } from './my-links.component';
import { LinkResponse, LinkService } from '../../services/link.service';
import { SESSION_EXPIRED_MESSAGE } from '../../utils/http-error.util';

describe('MyLinksComponent', () => {
  let fixture: ComponentFixture<MyLinksComponent>;
  let component: MyLinksComponent;
  let host: HTMLElement;
  let linkServiceMock: {
    get: ReturnType<typeof vi.fn>;
    delete: ReturnType<typeof vi.fn>;
  };

  const sampleLink: LinkResponse = {
    code: 'abc1234',
    shortUrl: 'https://sho.rt/abc1234',
    url: 'https://example.com',
    expiresAt: null,
  };

  beforeEach(async () => {
    linkServiceMock = {
      get: vi.fn(),
      delete: vi.fn(),
    };

    await TestBed.configureTestingModule({
      imports: [MyLinksComponent],
      providers: [
        provideRouter([]),
        { provide: LinkService, useValue: linkServiceMock },
      ],
    }).compileComponents();

    fixture = TestBed.createComponent(MyLinksComponent);
    component = fixture.componentInstance;
    host = fixture.nativeElement as HTMLElement;
    fixture.detectChanges();
    await fixture.whenStable();
  });

  function searchButton(): HTMLButtonElement {
    return host.querySelector('.lookup-bar button') as HTMLButtonElement;
  }

  function lookupInput(): HTMLInputElement {
    return host.querySelector('.lookup-bar input') as HTMLInputElement;
  }

  describe('lookup input and search button state', () => {
    it('disables search button when input is empty or whitespace-only', async () => {
      expect(searchButton().disabled).toBe(true);

      const input = lookupInput();
      input.value = '   ';
      input.dispatchEvent(new Event('input'));
      fixture.detectChanges();
      await fixture.whenStable();

      expect(searchButton().disabled).toBe(true);

      component.lookup();
      expect(linkServiceMock.get).not.toHaveBeenCalled();
    });

    it('enables search button for non-whitespace code and disables it while loading', async () => {
      const pending$ = new Subject<LinkResponse>();
      linkServiceMock.get.mockReturnValue(pending$);

      const input = lookupInput();
      input.value = 'abc1234';
      input.dispatchEvent(new Event('input'));
      fixture.detectChanges();
      await fixture.whenStable();

      expect(searchButton().disabled).toBe(false);

      searchButton().click();
      fixture.detectChanges();

      expect(component.loading).toBe(true);
      expect(searchButton().disabled).toBe(true);

      pending$.next(sampleLink);
      pending$.complete();
      fixture.detectChanges();

      expect(component.loading).toBe(false);
      expect(searchButton().disabled).toBe(false);
    });
  });

  describe('lookup race handling and error reporting', () => {
    it('cancels superseded lookup request when a new lookup starts', () => {
      const first$ = new Subject<LinkResponse>();
      const second$ = new Subject<LinkResponse>();
      const secondLink: LinkResponse = {
        code: 'xyz9999',
        shortUrl: 'https://sho.rt/xyz9999',
        url: 'https://second.example',
        expiresAt: null,
      };

      linkServiceMock.get.mockReturnValueOnce(first$).mockReturnValueOnce(second$);

      component.lookupCode = 'first11';
      component.lookup();

      expect(first$.observed).toBe(true);
      expect(component.loading).toBe(true);

      component.lookupCode = 'xyz9999';
      component.lookup();

      expect(first$.observed).toBe(false);
      expect(second$.observed).toBe(true);
      expect(component.loading).toBe(true);

      // Even if an earlier observable still emits, it is ignored and does not clear loading
      first$.next(sampleLink);
      expect(component.lookedUpLink).toBeNull();
      expect(component.loading).toBe(true);

      second$.next(secondLink);
      second$.complete();

      expect(component.lookedUpLink).toEqual(secondLink);
      expect(component.loading).toBe(false);
      expect(component.error).toBe('');
    });

    it('uses the captured trimmed code in 404 error even if lookupCode changes mid-flight', () => {
      const pending$ = new Subject<LinkResponse>();
      linkServiceMock.get.mockReturnValue(pending$);

      component.lookupCode = '  abc1234  ';
      component.lookup();

      expect(linkServiceMock.get).toHaveBeenCalledWith('abc1234');

      component.lookupCode = 'edited99';
      pending$.error({ status: 404 });

      expect(component.error).toBe('No link found with code "abc1234".');
      expect(component.loading).toBe(false);
    });

    it('sets session expired message and clears loading when lookup fails with 401 and empty body', () => {
      linkServiceMock.get.mockReturnValue(
        throwError(() => new HttpErrorResponse({ status: 401, statusText: 'Unauthorized', error: null })),
      );
      component.lookupCode = 'abc1234';

      component.lookup();

      expect(component.loading).toBe(false);
      expect(component.error).toBe(SESSION_EXPIRED_MESSAGE);
    });

    it('keeps lookup stream active after an error for subsequent searches', () => {
      linkServiceMock.get
        .mockReturnValueOnce(throwError(() => ({ status: 404 })))
        .mockReturnValueOnce(of(sampleLink));

      component.lookupCode = 'missing1';
      component.lookup();

      expect(component.error).toBe('No link found with code "missing1".');
      expect(component.loading).toBe(false);

      component.lookupCode = 'abc1234';
      component.lookup();

      expect(component.error).toBe('');
      expect(component.lookedUpLink).toEqual(sampleLink);
      expect(component.loading).toBe(false);
    });

    it('unsubscribes from in-flight lookup when component is destroyed', () => {
      const pending$ = new Subject<LinkResponse>();
      linkServiceMock.get.mockReturnValue(pending$);

      component.lookupCode = 'abc1234';
      component.lookup();

      expect(pending$.observed).toBe(true);

      fixture.destroy();

      expect(pending$.observed).toBe(false);
    });
  });

  describe('delete modal locking and stale error clearing', () => {
    it('disables Cancel button and ignores cancelDelete while delete is in flight', () => {
      const delete$ = new Subject<void>();
      linkServiceMock.delete.mockReturnValue(delete$);

      component.lookedUpLink = sampleLink;
      component.lookupCode = sampleLink.code;
      component.confirmDelete(sampleLink.code);
      fixture.detectChanges();

      const cancelButton = () =>
        host.querySelector('.dialog-actions button.btn-ghost') as HTMLButtonElement;
      const confirmButton = () =>
        host.querySelector('.dialog-actions button.btn-danger') as HTMLButtonElement;

      expect(cancelButton().disabled).toBe(false);

      confirmButton().click();
      fixture.detectChanges();

      expect(component.deleting).toBe(true);
      expect(cancelButton().disabled).toBe(true);
      expect(confirmButton().disabled).toBe(true);

      // Programmatic cancel/confirm/duplicate delete calls are ignored mid-flight
      component.cancelDelete();
      component.confirmDelete('other99');
      component.doDelete();
      fixture.detectChanges();

      expect(component.deleteCode).toBe(sampleLink.code);
      expect(linkServiceMock.delete).toHaveBeenCalledTimes(1);

      delete$.next();
      delete$.complete();
      fixture.detectChanges();

      expect(component.deleting).toBe(false);
      expect(component.deleteCode).toBe('');
      expect(component.lookedUpLink).toBeNull();
      expect(component.lookupCode).toBe('');
    });

    it('clears stale delete error when retrying delete', () => {
      const retryDelete$ = new Subject<void>();
      linkServiceMock.delete
        .mockReturnValueOnce(throwError(() => ({ status: 503, error: {} })))
        .mockReturnValueOnce(retryDelete$);

      component.lookedUpLink = sampleLink;
      component.lookupCode = sampleLink.code;

      // First delete attempt fails
      component.confirmDelete(sampleLink.code);
      component.doDelete();
      fixture.detectChanges();

      expect(component.error).toBe('Failed to delete link.');
      expect(component.deleting).toBe(false);
      expect(component.deleteCode).toBe('');
      expect(host.querySelector('.error-banner')?.textContent).toContain('Failed to delete link.');

      // Retry clears stale error immediately and stays clean on success
      component.confirmDelete(sampleLink.code);
      component.doDelete();
      fixture.detectChanges();

      expect(component.error).toBe('');
      expect(component.deleting).toBe(true);
      expect(host.querySelector('.error-banner')).toBeNull();

      retryDelete$.next();
      retryDelete$.complete();
      fixture.detectChanges();

      expect(component.error).toBe('');
      expect(component.deleting).toBe(false);
      expect(component.deleteCode).toBe('');
      expect(component.lookedUpLink).toBeNull();
      expect(component.lookupCode).toBe('');
      expect(host.querySelector('.error-banner')).toBeNull();
    });

    it('sets session expired message and resets delete state on 401 with empty body', () => {
      linkServiceMock.delete.mockReturnValue(
        throwError(() => new HttpErrorResponse({ status: 401, statusText: 'Unauthorized', error: null })),
      );
      component.deleteCode = 'abc1234';

      component.doDelete();

      expect(component.deleting).toBe(false);
      expect(component.deleteCode).toBe('');
      expect(component.error).toBe(SESSION_EXPIRED_MESSAGE);
    });
  });
});
