import { Component } from '@angular/core';
import { RouterLink } from '@angular/router';
import { CommonModule, DatePipe } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { LinkService, LinkResponse } from '../../services/link.service';

@Component({
  selector: 'app-create-link',
  imports: [RouterLink, CommonModule, FormsModule, DatePipe],
  templateUrl: './create-link.component.html',
  styleUrls: ['./create-link.component.scss'],
})
export class CreateLinkComponent {
  form = { url: '', alias: '', expiresAt: '' };
  loading = false;
  error = '';
  result: LinkResponse | null = null;
  copied = false;

  constructor(private linkService: LinkService) {}

  submit(): void {
    this.loading = true;
    this.error = '';
    this.result = null;

    this.linkService
      .create({
        url: this.form.url,
        alias: this.form.alias || null,
        expiresAt: this.form.expiresAt || null,
      })
      .subscribe({
        next: (link) => {
          this.result = link;
          this.loading = false;
        },
        error: (err) => {
          this.error =
            err.error?.detail ||
            err.error?.title ||
            'Failed to create link. Please try again.';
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
  }
}
