import { Routes } from '@angular/router';
import { DeliveriesPage } from './deliveries';
import { EndpointsPage } from './endpoints';
import { EventPage } from './event';

export const routes: Routes = [
  { path: 'deliveries', component: DeliveriesPage, title: 'Deliveries · Hookline' },
  { path: 'endpoints', component: EndpointsPage, title: 'Endpoints · Hookline' },
  { path: 'events/:id', component: EventPage, title: 'Event · Hookline' },
  { path: '**', redirectTo: 'deliveries' },
];
