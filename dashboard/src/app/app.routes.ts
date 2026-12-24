import { Routes } from '@angular/router';
import { DeliveriesPage } from './deliveries';
import { EndpointsPage } from './endpoints';
import { EventPage } from './event';

export const routes: Routes = [
  { path: 'deliveries', component: DeliveriesPage },
  { path: 'endpoints', component: EndpointsPage },
  { path: 'events/:id', component: EventPage },
  { path: '**', redirectTo: 'deliveries' },
];
