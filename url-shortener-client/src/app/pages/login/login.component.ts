import { Component } from '@angular/core';
import { Router } from '@angular/router';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { AuthService } from '../../services/auth.service';

@Component({
  selector: 'app-login',
  imports: [CommonModule, FormsModule],
  templateUrl: './login.component.html',
  styleUrls: ['./login.component.scss'],
})
export class LoginComponent {
  username = '';
  password = '';
  showPassword = false;
  loading = false;
  error = '';

  constructor(private auth: AuthService, private router: Router) {}

  async submit(): Promise<void> {
    if (!this.username || !this.password) return;
    this.loading = true;
    this.error = '';

    const ok = await this.auth.login(this.username, this.password);
    this.loading = false;

    if (ok) {
      this.router.navigate(['/create']);
    } else {
      this.error = 'Invalid username or password. Please try again.';
    }
  }

  quickFill(user: string, pass: string): void {
    this.username = user;
    this.password = pass;
    this.error = '';
  }
}
