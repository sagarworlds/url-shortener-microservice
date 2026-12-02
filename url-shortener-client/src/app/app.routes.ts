import { Routes } from '@angular/router';
import { HomeComponent } from './pages/home/home.component';
import { LoginComponent } from './pages/login/login.component';
import { CreateLinkComponent } from './pages/create-link/create-link.component';
import { MyLinksComponent } from './pages/my-links/my-links.component';
import { AnalyticsComponent } from './pages/analytics/analytics.component';
import { AuthGuard } from './guards/auth.guard';

export const routes: Routes = [
  { path: '', component: HomeComponent },
  { path: 'login', component: LoginComponent },
  { path: 'callback', component: HomeComponent },
  { path: 'create', component: CreateLinkComponent, canActivate: [AuthGuard] },
  { path: 'links', component: MyLinksComponent, canActivate: [AuthGuard] },
  { path: 'analytics/:code', component: AnalyticsComponent, canActivate: [AuthGuard] },
  { path: '**', redirectTo: '' },
];
