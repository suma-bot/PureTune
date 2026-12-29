import React, { useEffect, useRef, useState } from 'react';
import { X } from 'lucide-react';
import { useModalPresence } from './useModalPresence';

export interface TextPromptRequest {
  title: string;
  description: string;
  confirmLabel: string;
  initialValue?: string;
  placeholder?: string;
  onConfirm: (value: string) => Promise<void> | void;
}

export interface ConfirmRequest {
  title: string;
  description: string;
  confirmLabel: string;
  danger?: boolean;
  onConfirm: () => Promise<void> | void;
}

export const TextPromptModal: React.FC<{
  request: TextPromptRequest | null;
  onClose: () => void;
}> = ({ request, onClose }) => {
  const modal = useModalPresence(request);
  const current = modal.content;
  const [value, setValue] = useState('');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const inputRef = useRef<HTMLInputElement>(null);

  useEffect(() => {
    if (!request) return;
    setValue(request.initialValue ?? '');
    setError('');
    setBusy(false);
    const timer = window.setTimeout(() => {
      inputRef.current?.focus();
      inputRef.current?.select();
    }, 40);
    return () => window.clearTimeout(timer);
  }, [request]);

  useEffect(() => {
    if (!request) return;
    const onKey = (e: KeyboardEvent) => {
      if (e.key === 'Escape' && !busy) {
        e.stopPropagation();
        onClose();
      }
    };
    window.addEventListener('keydown', onKey, true);
    return () => window.removeEventListener('keydown', onKey, true);
  }, [request, busy, onClose]);

  if (!current) return null;

  const submit = async () => {
    const trimmed = value.trim();
    if (!trimmed) {
      setError('请输入有效名称');
      return;
    }
    if (trimmed.length > 80) {
      setError('名称不能超过 80 个字符');
      return;
    }
    setBusy(true);
    setError('');
    try {
      await current.onConfirm(trimmed);
      onClose();
    } catch (err: any) {
      setError(err?.message || '操作失败，请重试');
      setBusy(false);
    }
  };

  return (
    <div
      {...modal.props}
      onClick={() => { if (!busy) onClose(); }}
      className="fixed inset-0 z-[58] bg-black/50 backdrop-blur-sm flex items-center justify-center p-6"
    >
      <section
        role="dialog"
        aria-modal="true"
        aria-label={current.title}
        onClick={(e) => e.stopPropagation()}
        style={{
          background: 'var(--panel-bg, var(--bg-modal))',
          border: '1px solid var(--border-strong)',
          boxShadow: '0 24px 64px rgba(0, 0, 0, 0.5)',
        }}
        className="glass-panel w-full max-w-[404px] rounded-[20px] p-5 text-[var(--text-primary)]"
      >
        <div className="flex items-start justify-between gap-3">
          <div>
            <h2 className="text-[16px] font-bold leading-snug">{current.title}</h2>
            <p className="text-[12.5px] text-[var(--text-secondary)] mt-1 leading-relaxed">
              {current.description}
            </p>
          </div>
          <button
            disabled={busy}
            onClick={onClose}
            aria-label="关闭"
            className="w-7 h-7 rounded-full hover:bg-[var(--bg-hover)] flex items-center justify-center text-[var(--text-secondary)] hover:text-[var(--text-primary)] cursor-pointer shrink-0 disabled:opacity-40"
          >
            <X className="w-4 h-4" />
          </button>
        </div>

        <div className="mt-4">
          <input
            ref={inputRef}
            value={value}
            maxLength={80}
            disabled={busy}
            onChange={(e) => {
              setValue(e.target.value);
              if (error) setError('');
            }}
            onKeyDown={(e) => {
              if (e.key === 'Enter' && !busy) {
                e.preventDefault();
                void submit();
              }
            }}
            placeholder={current.placeholder || '输入混合歌单名称'}
            className="w-full h-10 px-3.5 rounded-xl bg-[var(--bg-canvas)] border border-[var(--border-subtle)] focus:border-[var(--accent)] text-[13px] text-[var(--text-primary)] placeholder:text-[var(--text-muted)] outline-none transition-colors"
          />
          {error && (
            <p className="text-[11.5px] text-[#FA2D48] mt-1.5 leading-snug">{error}</p>
          )}
        </div>

        <div className="mt-5 flex items-center justify-end gap-2">
          <button
            disabled={busy}
            onClick={onClose}
            className="px-4 h-9 rounded-full text-[12.5px] font-medium text-[var(--text-secondary)] hover:text-[var(--text-primary)] hover:bg-[var(--bg-hover)] cursor-pointer transition-colors disabled:opacity-40"
          >
            取消
          </button>
          <button
            disabled={busy || !value.trim()}
            onClick={() => void submit()}
            className="px-5 h-9 rounded-full bg-[var(--accent)] hover:brightness-110 disabled:opacity-45 text-white text-[12.5px] font-semibold cursor-pointer transition"
          >
            {busy ? '处理中...' : current.confirmLabel}
          </button>
        </div>
      </section>
    </div>
  );
};

export const ConfirmModal: React.FC<{
  request: ConfirmRequest | null;
  onClose: () => void;
}> = ({ request, onClose }) => {
  const modal = useModalPresence(request);
  const current = modal.content;
  const [busy, setBusy] = useState(false);

  useEffect(() => {
    if (request) setBusy(false);
  }, [request]);

  useEffect(() => {
    if (!request) return;
    const onKey = (e: KeyboardEvent) => {
      if (e.key === 'Escape' && !busy) {
        e.stopPropagation();
        onClose();
      }
    };
    window.addEventListener('keydown', onKey, true);
    return () => window.removeEventListener('keydown', onKey, true);
  }, [request, busy, onClose]);

  if (!current) return null;

  const confirm = async () => {
    setBusy(true);
    try {
      await current.onConfirm();
      onClose();
    } catch {
      setBusy(false);
    }
  };

  return (
    <div
      {...modal.props}
      onClick={() => { if (!busy) onClose(); }}
      className="fixed inset-0 z-[58] bg-black/50 backdrop-blur-sm flex items-center justify-center p-6"
    >
      <section
        role="dialog"
        aria-modal="true"
        aria-label={current.title}
        onClick={(e) => e.stopPropagation()}
        style={{
          background: 'var(--panel-bg, var(--bg-modal))',
          border: '1px solid var(--border-strong)',
          boxShadow: '0 24px 64px rgba(0, 0, 0, 0.5)',
        }}
        className="glass-panel w-full max-w-[404px] rounded-[20px] p-5 text-[var(--text-primary)]"
      >
        <div className="flex items-start justify-between gap-3">
          <h2 className="text-[16px] font-bold leading-snug">{current.title}</h2>
          <button
            disabled={busy}
            onClick={onClose}
            aria-label="关闭"
            className="w-7 h-7 rounded-full hover:bg-[var(--bg-hover)] flex items-center justify-center text-[var(--text-secondary)] hover:text-[var(--text-primary)] cursor-pointer shrink-0 disabled:opacity-40"
          >
            <X className="w-4 h-4" />
          </button>
        </div>

        <p className="text-[12.5px] text-[var(--text-secondary)] mt-2 leading-relaxed">
          {current.description}
        </p>

        <div className="mt-5 flex items-center justify-end gap-2">
          <button
            disabled={busy}
            onClick={onClose}
            className="px-4 h-9 rounded-full text-[12.5px] font-medium text-[var(--text-secondary)] hover:text-[var(--text-primary)] hover:bg-[var(--bg-hover)] cursor-pointer transition-colors disabled:opacity-40"
          >
            取消
          </button>
          <button
            disabled={busy}
            onClick={() => void confirm()}
            className={`px-5 h-9 rounded-full text-white text-[12.5px] font-semibold cursor-pointer transition hover:brightness-110 disabled:opacity-45 ${
              current.danger ? 'bg-[#E5394D]' : 'bg-[var(--accent)]'
            }`}
          >
            {busy ? '处理中...' : current.confirmLabel}
          </button>
        </div>
      </section>
    </div>
  );
};
