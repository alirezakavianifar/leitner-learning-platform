import React, { useEffect, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { api } from '../services/api';
import { useToast } from './ToastContext';
import { isExternalAssetUrl, resolveAdminAssetUrl } from '../utils/imageUrl';

interface ImageUploadFieldProps {
  label: string;
  value: string;
  onChange: (value: string) => void;
  category: 'covers' | 'packages' | 'banners';
  placeholder?: string;
  required?: boolean;
  previewMaxHeight?: string;
  previewFullWidth?: boolean;
}

export const ImageUploadField: React.FC<ImageUploadFieldProps> = ({
  label,
  value,
  onChange,
  category,
  placeholder = '/uploads/... or https://...',
  required = false,
  previewMaxHeight = '90px',
  previewFullWidth = false,
}) => {
  const { t } = useTranslation();
  const toast = useToast();
  const [uploading, setUploading] = useState(false);
  const [previewError, setPreviewError] = useState(false);

  const trimmed = value.trim();
  const resolvedSrc = resolveAdminAssetUrl(trimmed);
  const isExternal = isExternalAssetUrl(trimmed);
  const isCleartextHttp = trimmed.toLowerCase().startsWith('http://');

  useEffect(() => {
    setPreviewError(false);
  }, [trimmed]);

  const handleFileChange = async (e: React.ChangeEvent<HTMLInputElement>) => {
    const file = e.target.files?.[0];
    if (!file) return;

    if (file.size > 5 * 1024 * 1024) {
      toast.showError(t('media.file_too_large', 'Image size must not exceed 5MB.'));
      e.target.value = '';
      return;
    }

    setUploading(true);
    try {
      const res = await api.admin.uploadImage(file, category);
      if (res.success && res.url) {
        onChange(res.url);
        setPreviewError(false);
        toast.showSuccess(t('media.upload_success', 'Image uploaded and hosted permanently on server.'));
      }
    } catch (err: unknown) {
      const msg = err instanceof Error ? err.message : String(err);
      toast.showError(msg || t('media.upload_failed', 'Failed to upload image.'));
    } finally {
      setUploading(false);
      e.target.value = '';
    }
  };

  return (
    <div className="form-group">
      <label>{label}</label>
      <div style={{ display: 'flex', gap: '8px', alignItems: 'center', flexWrap: 'wrap' }}>
        <input
          type="text"
          value={value}
          onChange={(e) => onChange(e.target.value)}
          placeholder={placeholder}
          required={required}
          style={{ flex: '1 1 220px', direction: 'ltr', textAlign: 'left' }}
        />
        <label
          className="btn btn-secondary"
          style={{
            margin: 0,
            cursor: uploading ? 'not-allowed' : 'pointer',
            opacity: uploading ? 0.7 : 1,
            display: 'inline-flex',
            alignItems: 'center',
            gap: '6px',
            whiteSpace: 'nowrap',
            fontSize: '12.5px',
            padding: '8px 12px'
          }}
        >
          <span>{uploading ? t('media.uploading', 'Uploading...') : t('media.btn_upload', 'Upload Image')}</span>
          <input
            type="file"
            accept="image/png,image/jpeg,image/webp"
            onChange={handleFileChange}
            disabled={uploading}
            style={{ display: 'none' }}
          />
        </label>
        {trimmed && !required && (
          <button
            type="button"
            className="btn btn-secondary"
            onClick={() => onChange('')}
            style={{ fontSize: '12px', padding: '8px 10px' }}
          >
            {t('media.btn_clear', 'Clear')}
          </button>
        )}
      </div>

      {isExternal && (
        <small
          style={{
            color: isCleartextHttp ? '#ef4444' : '#f59e0b',
            display: 'block',
            marginTop: '6px',
            fontSize: '11.5px',
          }}
        >
          {isCleartextHttp
            ? t('media.http_warning', 'Plain http:// external URLs are blocked by Android mobile security and may stop loading. Upload the image directly instead.')
            : t('media.external_warning', 'External third-party URLs may expire or block hotlinking over time. Uploading directly keeps images hosted reliably on your server.')}
        </small>
      )}

      {trimmed && (
        <div style={{ marginTop: '8px' }}>
          {!previewError ? (
            <img
              src={resolvedSrc}
              alt="Preview"
              style={{
                width: previewFullWidth ? '100%' : undefined,
                maxHeight: previewMaxHeight,
                borderRadius: '6px',
                border: '1px solid var(--border-color)',
                objectFit: 'cover',
                display: 'block'
              }}
              onError={() => setPreviewError(true)}
            />
          ) : (
            <div
              style={{
                padding: '8px 10px',
                borderRadius: '6px',
                border: '1px solid rgba(239, 68, 68, 0.4)',
                background: 'rgba(239, 68, 68, 0.08)',
                color: '#ef4444',
                fontSize: '11.5px'
              }}
            >
              {t('media.preview_broken', 'Preview failed to load. Check the URL or upload a local image file.')}
            </div>
          )}
        </div>
      )}
    </div>
  );
};
