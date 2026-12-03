import { HttpErrorResponse } from '@angular/common/http';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { of, throwError } from 'rxjs';
import { vi } from 'vitest';
import { CreateLinkComponent } from './create-link.component';
import { CreateLinkRequest, LinkResponse, LinkService } from '../../services/link.service';
import { SESSION_EXPIRED_MESSAGE } from '../../utils/http-error.util';

describe('CreateLinkComponent', () => {
  describe('URL and custom alias validation', () => {
    let fixture: ComponentFixture<CreateLinkComponent>;
    let host: HTMLElement;
    let linkServiceMock: { create: ReturnType<typeof vi.fn> };

    beforeEach(async () => {
      linkServiceMock = {
        create: vi.fn().mockReturnValue(
          of({
            code: 'myCustomCode',
            shortUrl: 'https://sho.rt/myCustomCode',
            url: 'https://example.com',
            expiresAt: null,
          }),
        ),
      };

      await TestBed.configureTestingModule({
        imports: [CreateLinkComponent],
        providers: [
          provideRouter([]),
          { provide: LinkService, useValue: linkServiceMock },
        ],
      }).compileComponents();

      fixture = TestBed.createComponent(CreateLinkComponent);
      host = fixture.nativeElement as HTMLElement;
      fixture.detectChanges();
      await fixture.whenStable();
    });

    function setInputValue(selector: string, value: string): HTMLInputElement {
      const input = host.querySelector(selector) as HTMLInputElement;
      input.value = value;
      input.dispatchEvent(new Event('input'));
      input.dispatchEvent(new Event('blur'));
      fixture.detectChanges();
      return input;
    }

    function submitButton(): HTMLButtonElement {
      return host.querySelector('button[type="submit"]') as HTMLButtonElement;
    }

    it('uses a valid Base62 placeholder on the custom alias input', () => {
      const aliasInput = host.querySelector('#alias') as HTMLInputElement;
      expect(aliasInput.placeholder).toMatch(/^[a-zA-Z0-9]{3,32}$/);
    });

    it('disables submit and shows inline error for non-http(s) destination URL', async () => {
      setInputValue('#url', 'example.com');
      await fixture.whenStable();
      fixture.detectChanges();

      expect(submitButton().disabled).toBe(true);
      expect(host.querySelector('#url + .field-error')?.textContent).toContain(
        'Destination URL must be an absolute http or https URL.',
      );
    });

    it('disables submit and shows inline error for javascript: destination URL', async () => {
      setInputValue('#url', 'javascript:alert(1)');
      await fixture.whenStable();
      fixture.detectChanges();

      expect(submitButton().disabled).toBe(true);
      expect(host.querySelector('#url + .field-error')?.textContent).toContain(
        'Destination URL must be an absolute http or https URL.',
      );
    });

    it('disables submit and shows inline error for whitespace-only destination URL', async () => {
      setInputValue('#url', '   ');
      await fixture.whenStable();
      fixture.detectChanges();

      expect(submitButton().disabled).toBe(true);
      expect(host.querySelector('#url + .field-error')?.textContent).toContain(
        'Destination URL is required.',
      );
    });

    it.each(['my-custom-code', 'has_underscore', 'has space', '   '])(
      'disables submit and shows character error for invalid alias "%s"',
      async (badAlias) => {
        setInputValue('#url', 'https://example.com');
        setInputValue('#alias', badAlias);
        await fixture.whenStable();
        fixture.detectChanges();

        expect(submitButton().disabled).toBe(true);
        expect(host.querySelector('#alias + .field-error')?.textContent).toContain(
          'Custom alias may only contain letters (A-Z, a-z) and digits (0-9).',
        );
      },
    );

    it.each(['ab', 'a'.repeat(33)])(
      'disables submit and shows length error for out-of-bounds alias "%s"',
      async (badAlias) => {
        setInputValue('#url', 'https://example.com');
        setInputValue('#alias', badAlias);
        await fixture.whenStable();
        fixture.detectChanges();

        expect(submitButton().disabled).toBe(true);
        expect(host.querySelector('#alias + .field-error')?.textContent).toContain(
          'Custom alias must be between 3 and 32 characters.',
        );
      },
    );

    it('enables submit when URL is valid https and alias is omitted or valid Base62', async () => {
      setInputValue('#url', 'https://example.com/path?q=1');
      await fixture.whenStable();
      fixture.detectChanges();
      expect(submitButton().disabled).toBe(false);

      setInputValue('#alias', 'myCustomCode123');
      await fixture.whenStable();
      fixture.detectChanges();
      expect(submitButton().disabled).toBe(false);
      expect(host.querySelector('.field-error')).toBeNull();
    });
  });

  describe('expiry date handling', () => {
    let fixture: ComponentFixture<CreateLinkComponent>;
    let component: CreateLinkComponent;
    let createSpy: ReturnType<typeof vi.fn>;

    const stubResponse: LinkResponse = {
      code: 'abc1234',
      shortUrl: 'https://short.test/abc1234',
      url: 'https://example.com',
      expiresAt: '2026-12-02T10:00:00.000Z',
    };

    beforeEach(async () => {
      vi.useFakeTimers();
      vi.setSystemTime(new Date(2026, 11, 2, 10, 0, 0));

      createSpy = vi.fn().mockReturnValue(of(stubResponse));

      await TestBed.configureTestingModule({
        imports: [CreateLinkComponent],
        providers: [
          provideRouter([]),
          {
            provide: LinkService,
            useValue: { create: createSpy },
          },
        ],
      }).compileComponents();

      fixture = TestBed.createComponent(CreateLinkComponent);
      component = fixture.componentInstance;
      fixture.detectChanges();
    });

    afterEach(() => {
      vi.useRealTimers();
    });

    it('submit_withLocalExpiresAt_sendsUtcIsoTimestamp', () => {
      const localInput = '2026-12-02T15:30';
      component.form.url = 'https://example.com';
      component.form.expiresAt = localInput;

      component.submit();

      expect(createSpy).toHaveBeenCalledTimes(1);
      const payload = createSpy.mock.calls[0][0] as CreateLinkRequest;
      expect(payload.url).toBe('https://example.com');
      expect(payload.alias).toBeNull();
      expect(payload.expiresAt).toBe(new Date(localInput).toISOString());
      expect(payload.expiresAt).toMatch(/^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z$/);

      const roundTripped = new Date(payload.expiresAt!);
      expect(roundTripped.getFullYear()).toBe(2026);
      expect(roundTripped.getMonth()).toBe(11);
      expect(roundTripped.getDate()).toBe(2);
      expect(roundTripped.getHours()).toBe(15);
      expect(roundTripped.getMinutes()).toBe(30);
    });

    it('submit_withoutExpiresAt_sendsNull', () => {
      component.form.url = 'https://example.com';
      component.form.expiresAt = '';

      component.submit();

      expect(createSpy).toHaveBeenCalledWith({
        url: 'https://example.com',
        alias: null,
        expiresAt: null,
      });
    });

    it('submit_withPastExpiresAt_setsErrorAndSkipsServiceCall', () => {
      component.form.url = 'https://example.com';
      component.form.expiresAt = '2026-12-02T09:59';
      fixture.detectChanges();

      component.submit();
      fixture.detectChanges();

      expect(createSpy).not.toHaveBeenCalled();
      expect(component.error).toBe('Expiry date must be in the future.');

      const compiled = fixture.nativeElement as HTMLElement;
      expect(compiled.querySelector('#expiresAt + .field-error')?.textContent).toContain(
        'Expiry date must be in the future.',
      );
      const submitButton = compiled.querySelector('button[type="submit"]') as HTMLButtonElement;
      expect(submitButton.disabled).toBe(true);
    });

    it('minExpiresAt_usesLocalDateTimeFormat', () => {
      expect(component.minExpiresAt).toBe('2026-12-02T10:00');

      const compiled = fixture.nativeElement as HTMLElement;
      const expiresInput = compiled.querySelector('#expiresAt') as HTMLInputElement;
      expect(expiresInput.min).toBe('2026-12-02T10:00');
    });

    it('submit_withWhitespaceExpiresAt_sendsNull', () => {
      component.form.url = 'https://example.com';
      component.form.expiresAt = '   ';

      component.submit();

      expect(createSpy).toHaveBeenCalledWith({
        url: 'https://example.com',
        alias: null,
        expiresAt: null,
      });
    });

    it('reset_clearsFormAndErrorAndRefreshesMinExpiresAt', () => {
      component.form.url = 'https://example.com';
      component.form.expiresAt = '2026-12-02T09:59';
      component.error = 'Expiry date must be in the future.';
      component.result = stubResponse;

      vi.setSystemTime(new Date(2026, 11, 2, 11, 15, 0));
      component.reset();

      expect(component.result).toBeNull();
      expect(component.error).toBe('');
      expect(component.form).toEqual({ url: '', alias: '', expiresAt: '' });
      expect(component.minExpiresAt).toBe('2026-12-02T11:15');
    });

    it('submit_when401WithEmptyBody_setsSessionExpiredMessageAndClearsLoading', () => {
      createSpy.mockReturnValue(
        throwError(() => new HttpErrorResponse({ status: 401, statusText: 'Unauthorized', error: null })),
      );
      component.form.url = 'https://example.com';

      component.submit();

      expect(component.loading).toBe(false);
      expect(component.error).toBe(SESSION_EXPIRED_MESSAGE);
    });
  });
});
