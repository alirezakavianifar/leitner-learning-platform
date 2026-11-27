import { getBaseUrl } from '../services/api';

/**
 * Resolves a stored relative asset path (e.g. "/uploads/covers/...") or
 * absolute URL into a browser-loadable URL anchored to the API origin.
 */
export function resolveAdminAssetUrl(url?: string | null): string {
  const trimmed = (url ?? '').trim();
  if (!trimmed) return '';
  if (
    trimmed.startsWith('http://') ||
    trimmed.startsWith('https://') ||
    trimmed.startsWith('data:') ||
    trimmed.startsWith('blob:')
  ) {
    return trimmed;
  }

  const originBase = getBaseUrl().replace(/\/api\/v1\/?$/, '');
  const cleanPath = trimmed.startsWith('/') ? trimmed : `/${trimmed}`;
  return `${originBase}${cleanPath}`;
}

export function isExternalAssetUrl(url?: string | null): boolean {
  const trimmed = (url ?? '').trim().toLowerCase();
  if (!trimmed) return false;
  if (!trimmed.startsWith('http://') && !trimmed.startsWith('https://')) {
    return false;
  }
  return !trimmed.includes('/uploads/');
}
