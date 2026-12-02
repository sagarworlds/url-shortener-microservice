import { Component } from '@angular/core';
import { RouterLink } from '@angular/router';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { Router } from '@angular/router';
import { LinkService, LinkResponse } from '../../services/link.service';

@Component({
  selector: 'app-my-links',
  imports: [RouterLink, CommonModule, FormsModule],
  templateUrl: './my-links.component.html',
  styleUrls: ['./my-links.component.scss'],
})
export class MyLinksComponent {
  lookupCode = '';
  lookedUpLink: LinkResponse | null = null;
  loading = false;
  error = '';
  deleteCode = '';
  deleting = false;

  constructor(private linkService: LinkService, private router: Router) {}

  lookup(): void {
    if (!this.lookupCode.trim()) return;
    this.loading = true;
    this.error = '';
    this.lookedUpLink = null;

    this.linkService.get(this.lookupCode.trim()).subscribe({
      next: (link) => {
        this.lookedUpLink = link;
        this.loading = false;
      },
      error: (err) => {
        this.error =
          err.status === 404
            ? `No link found with code "${this.lookupCode}".`
            : err.error?.title || 'Failed to look up link.';
        this.loading = false;
      },
    });
  }

  confirmDelete(code: string): void {
    this.deleteCode = code;
  }

  cancelDelete(): void {
    this.deleteCode = '';
  }

  doDelete(): void {
    this.deleting = true;
    this.linkService.delete(this.deleteCode).subscribe({
      next: () => {
        this.deleting = false;
        this.deleteCode = '';
        this.lookedUpLink = null;
        this.lookupCode = '';
      },
      error: (err) => {
        this.error = err.error?.title || 'Failed to delete link.';
        this.deleting = false;
        this.deleteCode = '';
      },
    });
  }
}
