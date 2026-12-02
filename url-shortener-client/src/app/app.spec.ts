import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { App } from './app';
import { AuthService } from './services/auth.service';

describe('App', () => {
  let authServiceMock: {
    configure: ReturnType<typeof vi.fn>;
    init: ReturnType<typeof vi.fn>;
    logout: ReturnType<typeof vi.fn>;
    isLoggedIn: boolean;
    userName: string;
  };

  beforeEach(async () => {
    authServiceMock = {
      configure: vi.fn(),
      init: vi.fn().mockResolvedValue(undefined),
      logout: vi.fn(),
      isLoggedIn: false,
      userName: '',
    };

    await TestBed.configureTestingModule({
      imports: [App],
      providers: [
        provideRouter([]),
        { provide: AuthService, useValue: authServiceMock },
      ],
    }).compileComponents();
  });

  it('should create the app', () => {
    const fixture = TestBed.createComponent(App);
    const app = fixture.componentInstance;
    expect(app).toBeTruthy();
  });

  it('should configure and initialize auth on init', () => {
    const fixture = TestBed.createComponent(App);
    fixture.detectChanges();
    expect(authServiceMock.configure).toHaveBeenCalledTimes(1);
    expect(authServiceMock.init).toHaveBeenCalledTimes(1);
  });

  it('should render navbar and router outlet', async () => {
    const fixture = TestBed.createComponent(App);
    fixture.detectChanges();
    await fixture.whenStable();
    const compiled = fixture.nativeElement as HTMLElement;
    expect(compiled.querySelector('app-navbar')).not.toBeNull();
    expect(compiled.querySelector('main router-outlet')).not.toBeNull();
  });
});
