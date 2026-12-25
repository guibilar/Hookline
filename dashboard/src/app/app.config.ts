import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { ApplicationConfig, inject, provideBrowserGlobalErrorListeners } from '@angular/core';
import { provideRouter, withComponentInputBinding, withHashLocation } from '@angular/router';
import { tap } from 'rxjs';
import { routes } from './app.routes';
import { Session } from './api';

export const appConfig: ApplicationConfig = {
  providers: [
    provideBrowserGlobalErrorListeners(),
    provideRouter(routes, withHashLocation(), withComponentInputBinding()),
    provideHttpClient(
      withInterceptors([
        (request, next) => {
          const session = inject(Session);
          const key = session.key();
          return next(
            key ? request.clone({ setHeaders: { Authorization: `Bearer ${key}` } }) : request,
          ).pipe(
            tap({
              // A late answer for an old key must not end the session of a new one.
              error: (e) => e.status === 401 && key === session.key() && session.reject(),
            }),
          );
        },
      ]),
    ),
  ],
};
