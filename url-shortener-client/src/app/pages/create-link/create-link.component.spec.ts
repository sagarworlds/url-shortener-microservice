import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { of } from 'rxjs';
import { CreateLinkComponent } from './create-link.component';
import { CreateLinkRequest, LinkResponse, LinkService } from '../../services/link.service';

describe('CreateLinkComponent', () => {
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
    expect(compiled.querySelector('.field-error')?.textContent).toContain(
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
});
