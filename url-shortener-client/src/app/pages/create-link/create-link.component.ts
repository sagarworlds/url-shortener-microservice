import { Component } from '@angular/core';
import { RouterLink } from '@angular/router';
import { CommonModule, DatePipe } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { LinkService, LinkResponse } from '../../services/link.service';
import { getApiErrorMessage } from '../../utils/http-error.util';
import { HttpUrlValidatorDirective } from '../../validators/http-url.validator';

@Component({
  selector: 'app-create-link',
  imports: [RouterLink, CommonModule, FormsModule, DatePipe, HttpUrlValidatorDirective],
  templateUrl: './create-link.component.html',
  styleUrls: ['./create-link.component.scss'],
})
export class CreateLinkComponent {
  form = { url: '', alias: '', expiresAt: '' };
  minExpiresAt = CreateLinkComponent.formatLocalDateTime(new Date());
  loading = false;
  error = '';
  result: LinkResponse | null = null;
  copied = false;

  constructor(private linkService: LinkService) {}

  get expiresAtError(): string {
    const value = this.form.expiresAt.trim();
    if (!value) {
      return '';
    }

    const parsed = new Date(value);
    if (Number.isNaN(parsed.getTime())) {
      return 'Please enter a valid expiry date and time.';
    }

    if (parsed.getTime() <= Date.now()) {
      return 'Expiry date must be in the future.';
    }

    return '';
  }

  submit(): void {
    const validationError = this.expiresAtError;
    if (validationError) {
      this.error = validationError;
      return;
    }

    this.loading = true;
    this.error = '';
    this.result = null;

    this.linkService
      .create({
        url: this.form.url,
        alias: this.form.alias || null,
        expiresAt: CreateLinkComponent.toUtcIsoString(this.form.expiresAt),
      })
      .subscribe({
        next: (link) => {
          this.result = link;
          this.loading = false;
        },
        error: (err) => {
          this.error = getApiErrorMessage(err, 'Failed to create link. Please try again.');
          this.loading = false;
        },
      });
  }

  copy(text: string): void {
    navigator.clipboard.writeText(text).then(() => {
      this.copied = true;
      setTimeout(() => (this.copied = false), 2000);
    });
  }

  reset(): void {
    this.result = null;
    this.form = { url: '', alias: '', expiresAt: '' };
    this.error = '';
    this.minExpiresAt = CreateLinkComponent.formatLocalDateTime(new Date());
  }

  // HTML datetime-local inputs emit offsetless browser-local strings; convert to
  // explicit UTC ISO-8601 so the API and PostgreSQL timestamptz store the exact instant.
  private static toUtcIsoString(localDateTime: string): string | null {
    const trimmed = localDateTime.trim();
    if (!trimmed) {
      return null;
    }

    return new Date(trimmed).toISOString();
  }

  private static formatLocalDateTime(date: Date): string {
    const pad = (value: number) => String(value).padStart(2, '0');
    return (
      `${date.getFullYear()}-${pad(date.getMonth() + 1)}-${pad(date.getDate())}` +
      `T${pad(date.getHours())}:${pad(date.getMinutes())}`
    );
  }
}
