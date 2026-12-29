import React, { useEffect } from 'react';
import { Sparkles, LayoutGrid, Compass, Music2, Sliders, X, ArrowRight } from 'lucide-react';
import { useModalPresence } from './useModalPresence';

interface WhatsNewModalProps {
  open: boolean;
  version: string;
  onClose: () => void;
}

const HIGHLIGHTS = [
  {
    icon: LayoutGrid,
    title: 'WebView2 GPU 渲染引擎与精致视觉',
    desc: '同步上游 v1.4.0–v1.4.1 新一代 GPU 前端引擎，内置 Inter Variable 并适配 SF Pro / 鸿蒙黑体，支持自动隐藏滚动条、侧边栏悬停展开与待播队列拖拽排序。',
  },
  {
    icon: Compass,
    title: '音乐云盘与跨平台混合歌单完整保留',
    desc: '完整保留网易云音乐云盘浏览、原文件播放、分块上传（支持取消）与删除确认，以及本机跨平台混合歌单、整张歌单多选导入、批量选择与下一首播放。',
  },
  {
    icon: Music2,
    title: '本地音乐、QQ 歌单与歌词体验升级',
    desc: '修复 QQ 音乐自建歌单写入与大歌单分页，全面扩展本地音频封面、内嵌歌词与外挂 LRC 自动编码探测，继续移除每日推荐与歌曲漫游。',
  },
  {
    icon: Sliders,
    title: '一键覆盖更新与发烧音频内核',
    desc: '设置页支持直接拉取 suma-bot/PureTune 最新 Release 一键覆盖升级（自动保留账号、设置与混合歌单），保留 BASS 无缝连播、WASAPI 独占与关闭到托盘偏好。',
  },
];

export const WhatsNewModal: React.FC<WhatsNewModalProps> = ({ open, version, onClose }) => {
  const modal = useModalPresence(open ? true : null);

  useEffect(() => {
    if (!open) return;
    const onKey = (e: KeyboardEvent) => {
      if (e.key === 'Escape') {
        e.stopPropagation();
        onClose();
      }
    };
    window.addEventListener('keydown', onKey, true);
    return () => window.removeEventListener('keydown', onKey, true);
  }, [open, onClose]);

  if (!modal.content) return null;

  return (
    <div
      {...modal.props}
      onClick={onClose}
      className="fixed inset-0 z-[59] bg-black/50 backdrop-blur-sm flex items-center justify-center p-6"
    >
      <section
        role="dialog"
        aria-modal="true"
        aria-label={`PureTune v${version} 更新说明`}
        onClick={(e) => e.stopPropagation()}
        style={{
          background: 'var(--panel-bg, var(--bg-modal))',
          border: '1px solid var(--border-strong)',
          boxShadow: '0 24px 64px rgba(0, 0, 0, 0.45)',
        }}
        className="glass-panel w-full max-w-[540px] max-h-[calc(100dvh-48px)] rounded-[24px] flex flex-col overflow-hidden text-[var(--text-primary)]"
      >
        {/* Header */}
        <header className="px-6 pt-6 pb-4 flex items-start justify-between gap-3">
          <div className="flex items-center gap-3.5">
            <div className="w-11 h-11 rounded-[12px] overflow-hidden shadow-md ring-1 ring-[var(--border-subtle)] shrink-0">
              <img src="./app.ico" alt="" draggable={false} className="w-full h-full scale-[1.08475]" />
            </div>
            <div>
              <div className="flex items-center gap-2">
                <h2 className="text-[19px] font-bold tracking-tight leading-tight">
                  欢迎来到 PureTune
                </h2>
                <span className="px-2 py-0.5 rounded-full text-[11px] font-semibold bg-[var(--accent-soft)] text-[var(--accent)] tnum">
                  v{version}
                </span>
              </div>
              <p className="text-[12.5px] text-[var(--text-secondary)] mt-0.5">
                全新 GPU 渲染引擎 · 视觉、歌手/搜索页与播控体验全面进化
              </p>
            </div>
          </div>
          <button
            onClick={onClose}
            aria-label="关闭更新说明"
            className="w-8 h-8 rounded-full hover:bg-[var(--bg-hover)] flex items-center justify-center text-[var(--text-secondary)] hover:text-[var(--text-primary)] transition-colors cursor-pointer shrink-0"
          >
            <X className="w-4 h-4" />
          </button>
        </header>

        {/* Highlights list */}
        <div className="px-6 pb-5 overflow-y-auto space-y-2.5">
          {HIGHLIGHTS.map((item) => {
            const Icon = item.icon;
            return (
              <div
                key={item.title}
                className="p-3.5 rounded-[14px] bg-[var(--bg-surface)] border border-[var(--border-subtle)] flex items-start gap-3"
              >
                <div className="w-8 h-8 rounded-[9px] bg-[var(--accent-soft)] text-[var(--accent)] flex items-center justify-center shrink-0 mt-0.5">
                  <Icon className="w-[16px] h-[16px]" strokeWidth={1.9} />
                </div>
                <div className="min-w-0 flex-1">
                  <div className="text-[13.5px] font-semibold text-[var(--text-primary)] leading-snug">
                    {item.title}
                  </div>
                  <p className="text-[12px] text-[var(--text-secondary)] leading-relaxed mt-1">
                    {item.desc}
                  </p>
                </div>
              </div>
            );
          })}
        </div>

        {/* Footer */}
        <footer className="px-6 py-4 border-t border-[var(--border-subtle)] flex items-center justify-between gap-3">
          <div className="flex items-center gap-1.5 text-[11.5px] text-[var(--text-muted)]">
            <Sparkles className="w-3.5 h-3.5 text-[var(--accent)]" />
            <span>下一步将为你指引左上角侧边栏与歌单入口</span>
          </div>
          <button
            onClick={onClose}
            className="px-5 h-9 rounded-full bg-[var(--accent)] hover:brightness-110 active:scale-[0.98] text-white text-[13px] font-semibold inline-flex items-center gap-1.5 shadow-sm transition cursor-pointer shrink-0"
          >
            <span>开始体验</span>
            <ArrowRight className="w-3.5 h-3.5" />
          </button>
        </footer>
      </section>
    </div>
  );
};
