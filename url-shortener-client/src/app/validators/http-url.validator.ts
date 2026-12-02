import { Directive } from '@angular/core';
import { AbstractControl, NG_VALIDATORS, ValidationErrors, Validator } from '@angular/forms';

/**
 * Validates that a non-empty value is an absolute http or https URL,
 * matching the Links API DestinationUrl domain rule.
 */
export function validateHttpUrl(value: unknown): ValidationErrors | null {
  if (value === null || value === undefined || value === '') {
    return null;
  }

  const raw = String(value).trim();
  if (!raw || !/^https?:\/\//i.test(raw)) {
    return { httpUrl: true };
  }

  try {
    const parsed = new URL(raw);
    if (
      (parsed.protocol === 'http:' || parsed.protocol === 'https:') &&
      parsed.hostname.length > 0
    ) {
      return null;
    }
  } catch {
    // URL constructor rejects malformed URLs; fall through to validation error.
  }

  return { httpUrl: true };
}

@Directive({
  selector: '[appHttpUrl][ngModel]',
  standalone: true,
  providers: [
    {
      provide: NG_VALIDATORS,
      useExisting: HttpUrlValidatorDirective,
      multi: true,
    },
  ],
})
export class HttpUrlValidatorDirective implements Validator {
  validate(control: AbstractControl): ValidationErrors | null {
    return validateHttpUrl(control.value);
  }
}
