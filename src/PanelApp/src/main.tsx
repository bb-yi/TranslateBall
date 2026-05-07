import React, { useEffect, useMemo, useRef, useState } from 'react';
import { createRoot } from 'react-dom/client';
import {
  Check,
  ChevronDown,
  Clipboard,
  Download,
  KeyRound,
  Languages,
  Loader2,
  Minimize2,
  Pin,
  PinOff,
  RefreshCcw,
  RotateCw,
  X,
} from 'lucide-react';
import './style.css';

type Side = 'left' | 'right';
type SizePreset = 'compact' | 'mini';
type TranslationMode = 'auto' | 'online' | 'offline';
type OnlineProvider = 'baidu' | 'google' | 'microsoft';

type LanguageDescriptor = {
  code: string;
  name: string;
};

type Segment = {
  id: string;
  text: string;
  separatorAfter?: string;
};

type SidecarError = {
  code: string;
  message: string;
  recoverable: boolean;
};

type BootstrapState = {
  serviceReady: boolean;
  dependencyError?: string | null;
  usingBundledPython: boolean;
  installedPairs: string[];
  languages: LanguageDescriptor[];
  translationMode?: TranslationMode;
  onlineProvider?: OnlineProvider;
  providerConfiguration?: ProviderConfiguration;
};

type SettingsState = {
  sizePreset: SizePreset;
  panelPinned: boolean;
  panelWidth: number;
  panelHeight: number;
  translationMode?: TranslationMode;
  onlineProvider?: OnlineProvider;
  providerConfiguration?: ProviderConfiguration;
};

type UiMessage =
  | { type: 'bootstrapState'; payload: BootstrapState }
  | { type: 'settingsChanged'; payload: SettingsState }
  | { type: 'translationResult'; payload: { revision: number; sourceSide: Side; segments: Segment[]; provider?: TranslationProvider } }
  | { type: 'translationError'; payload: { revision: number; sourceSide: Side; error: SidecarError } }
  | { type: 'providerTestResult'; payload: { requestedProvider: OnlineProvider; ok: boolean; providerMetadata?: TranslationProvider; sample?: string | null } }
  | { type: 'providerTestError'; payload: { provider: OnlineProvider; error: SidecarError } }
  | { type: 'installProgress'; payload: InstallProgress }
  | { type: 'modelsInstalled'; payload: { installedPairs: string[]; languages: LanguageDescriptor[] } }
  | { type: 'installationError'; payload: { error: SidecarError } }
  | { type: 'copyComplete'; payload: { ok: boolean } };

type InstallProgress = {
  pair: string;
  status: string;
  progress: number;
  downloadedBytes?: number;
  totalBytes?: number;
};

type ProviderConfiguration = {
  baiduConfigured: boolean;
  googleConfigured: boolean;
  microsoftConfigured: boolean;
};

type TranslationProvider = {
  id: 'argos' | 'baidu' | 'google' | 'microsoft' | string;
  label: string;
  kind: 'offline' | 'online' | string;
  fallbackUsed: boolean;
  fallbackReason?: string | null;
};

type SourceBadge = {
  label: string;
  providerId: string;
  state: 'input' | 'pending' | 'provider';
  fallback?: boolean;
};

type TextToken = {
  key: string;
  text: string;
  segmentId: string;
  isWord: boolean;
  wordIndex: number;
  normalized: string;
};

type TokenSideData = {
  tokens: TextToken[];
  wordCounts: Map<string, number>;
  normalizedIndex: Map<string, Map<string, number[]>>;
};

type ActiveToken = {
  side: Side;
  segmentId: string;
  wordIndex: number;
  normalized: string;
};

type TokenHighlight = 'none' | 'word' | 'segment';

type TokenHighlightPlan = {
  segmentId: string;
  wordIndexes: Set<number> | null;
  fallbackSegment: boolean;
} | null;

declare global {
  interface Window {
    chrome?: {
      webview?: {
        postMessage: (message: unknown) => void;
        addEventListener: (event: 'message', handler: (event: MessageEvent<UiMessage>) => void) => void;
        removeEventListener: (event: 'message', handler: (event: MessageEvent<UiMessage>) => void) => void;
      };
    };
  }
}

const defaultLanguages: LanguageDescriptor[] = [
  { code: 'zh', name: 'Chinese' },
  { code: 'en', name: 'English' },
];

const editorPlaceholders: Record<Side, string> = {
  left: '输入中文...',
  right: 'Type English...',
};

const requiredPairs = [
  { sourceLang: 'zh', targetLang: 'en' },
  { sourceLang: 'en', targetLang: 'zh' },
];

const panelSessionId = createPanelSessionId();
const wordSegmenterCache = new Map<string, { segment(input: string): Iterable<{ segment: string; isWordLike?: boolean }> }>();

const inputBadge: SourceBadge = { label: '输入', providerId: 'input', state: 'input' };
const pendingBadge: SourceBadge = { label: '翻译中', providerId: 'pending', state: 'pending' };

function App() {
  const [leftLang, setLeftLang] = useState('zh');
  const [rightLang, setRightLang] = useState('en');
  const [languages, setLanguages] = useState<LanguageDescriptor[]>(defaultLanguages);
  const [installedPairs, setInstalledPairs] = useState<string[]>([]);
  const [serviceReady, setServiceReady] = useState(false);
  const [dependencyError, setDependencyError] = useState<string | null>(null);
  const [leftText, setLeftText] = useState('');
  const [rightText, setRightText] = useState('');
  const [leftSegments, setLeftSegments] = useState<Segment[]>([]);
  const [rightSegments, setRightSegments] = useState<Segment[]>([]);
  const [activeToken, setActiveToken] = useState<ActiveToken | null>(null);
  const [status, setStatus] = useState('Starting local translator');
  const [installProgress, setInstallProgress] = useState<InstallProgress | null>(null);
  const [isInstalling, setIsInstalling] = useState(false);
  const [isTranslating, setIsTranslating] = useState(false);
  const [lastEditedSide, setLastEditedSide] = useState<Side>('left');
  const [copyState, setCopyState] = useState<Side | null>(null);
  const [panelPinned, setPanelPinned] = useState(false);
  const [sizePreset, setSizePreset] = useState<SizePreset>('compact');
  const [translationMode, setTranslationMode] = useState<TranslationMode>('auto');
  const [onlineProvider, setOnlineProvider] = useState<OnlineProvider>('baidu');
  const [providerConfiguration, setProviderConfiguration] = useState<ProviderConfiguration>({
    baiduConfigured: false,
    googleConfigured: false,
    microsoftConfigured: true,
  });
  const [credentialEditorOpen, setCredentialEditorOpen] = useState(false);
  const [credentialDraft, setCredentialDraft] = useState({
    baiduAppId: '',
    baiduSecret: '',
  });
  const [providerTest, setProviderTest] = useState<{ provider: OnlineProvider; status: 'idle' | 'testing' | 'ok' | 'error'; message: string }>({
    provider: 'baidu',
    status: 'idle',
    message: '',
  });
  const [leftSourceBadge, setLeftSourceBadge] = useState<SourceBadge>(inputBadge);
  const [rightSourceBadge, setRightSourceBadge] = useState<SourceBadge>(inputBadge);

  const revisionRef = useRef(0);
  const latestRequestRef = useRef<{ revision: number; sourceSide: Side; segments: Segment[] } | null>(null);
  const debounceRef = useRef<number | null>(null);
  const activeTokenRef = useRef<ActiveToken | null>(null);
  const textRefs = {
    left: useRef<HTMLTextAreaElement | null>(null),
    right: useRef<HTMLTextAreaElement | null>(null),
  };
  const scrollSyncRef = useRef(false);
  const panelDragRef = useRef<{ pointerId: number; lastX: number; lastY: number } | null>(null);
  const panelResizeRef = useRef<{ pointerId: number; edge: string; lastX: number; lastY: number } | null>(null);

  const leftTokenData = useMemo(
    () => buildTokenSideData(leftText, leftLang, leftSegments.length ? leftSegments : splitIntoSegments(leftText)),
    [leftSegments, leftText, leftLang],
  );
  const rightTokenData = useMemo(
    () => buildTokenSideData(rightText, rightLang, rightSegments.length ? rightSegments : splitIntoSegments(rightText)),
    [rightSegments, rightText, rightLang],
  );

  const allRequiredModelsInstalled = useMemo(() => {
    return requiredPairs.every((pair) => installedPairs.includes(`${pair.sourceLang}-${pair.targetLang}`));
  }, [installedPairs]);
  const editorRows = useMemo(() => estimateEditorRows(leftText, rightText), [leftText, rightText]);
  const editorTargetHeight = Math.max(118, Math.min(360, editorRows * 23 + 32));

  useEffect(() => {
    const handler = (event: MessageEvent<UiMessage>) => {
      const message = event.data;
      switch (message.type) {
        case 'bootstrapState':
          setServiceReady(message.payload.serviceReady);
          setDependencyError(message.payload.dependencyError ?? null);
          setInstalledPairs(message.payload.installedPairs ?? []);
          setLanguages(message.payload.languages?.length ? message.payload.languages : defaultLanguages);
          setTranslationMode(normalizeTranslationMode(message.payload.translationMode));
          setOnlineProvider(normalizeOnlineProvider(message.payload.onlineProvider));
          setProviderConfiguration(normalizeProviderConfiguration(message.payload.providerConfiguration));
          setStatus(message.payload.serviceReady ? 'Local translator ready' : 'Translator runtime needs setup');
          break;
        case 'settingsChanged':
          setPanelPinned(Boolean(message.payload.panelPinned));
          setSizePreset(message.payload.sizePreset === 'mini' ? 'mini' : 'compact');
          setTranslationMode(normalizeTranslationMode(message.payload.translationMode));
          setOnlineProvider(normalizeOnlineProvider(message.payload.onlineProvider));
          setProviderConfiguration(normalizeProviderConfiguration(message.payload.providerConfiguration));
          break;
        case 'translationResult':
          if (!latestRequestRef.current || latestRequestRef.current.revision !== message.payload.revision) {
            return;
          }
          setIsTranslating(false);
          applyTranslationResult(message.payload.sourceSide, message.payload.segments, message.payload.provider);
          setStatus(providerStatusText(message.payload.provider));
          break;
        case 'translationError':
          if (!latestRequestRef.current || latestRequestRef.current.revision !== message.payload.revision) {
            return;
          }
          setIsTranslating(false);
          setStatus(message.payload.error.message);
          break;
        case 'providerTestResult':
          setProviderTest({
            provider: normalizeOnlineProvider(message.payload.requestedProvider),
            status: 'ok',
            message: `可用 · ${message.payload.sample ?? message.payload.providerMetadata?.label ?? ''}`.trim(),
          });
          setStatus(`${providerLabel(normalizeOnlineProvider(message.payload.requestedProvider))} ready`);
          break;
        case 'providerTestError':
          setProviderTest({
            provider: normalizeOnlineProvider(message.payload.provider),
            status: 'error',
            message: message.payload.error.message,
          });
          setStatus(message.payload.error.message);
          break;
        case 'installProgress':
          setInstallProgress(message.payload);
          setStatus(`${message.payload.pair} ${message.payload.status}`);
          break;
        case 'modelsInstalled':
          setIsInstalling(false);
          setInstallProgress(null);
          setInstalledPairs(message.payload.installedPairs);
          setLanguages(message.payload.languages.length ? message.payload.languages : defaultLanguages);
          setStatus('Models installed');
          break;
        case 'installationError':
          setIsInstalling(false);
          setStatus(message.payload.error.message);
          break;
        case 'copyComplete':
          break;
      }
    };

    window.chrome?.webview?.addEventListener('message', handler);
    postToHost('ready', { panelSessionId });
    return () => window.chrome?.webview?.removeEventListener('message', handler);
  }, []);

  function updateActiveToken(token: ActiveToken | null) {
    const current = activeTokenRef.current;
    if (isSameActiveToken(current, token)) {
      return;
    }

    activeTokenRef.current = token;
    setActiveToken(token);
  }

  function applyTranslationResult(sourceSide: Side, translatedSegments: Segment[], provider?: TranslationProvider) {
    const sourceSegments = latestRequestRef.current?.sourceSide === sourceSide
      ? latestRequestRef.current.segments
      : translatedSegments;
    const translatedText = joinSegments(translatedSegments, sourceSegments);
    const badge = badgeFromProvider(provider);
    if (sourceSide === 'left') {
      setRightText(translatedText);
      setRightSegments(translatedSegments);
      setRightSourceBadge(badge);
    } else {
      setLeftText(translatedText);
      setLeftSegments(translatedSegments);
      setLeftSourceBadge(badge);
    }
  }

  function handleTextChange(side: Side, value: string) {
    updateActiveToken(null);
    setLastEditedSide(side);
    const detectedLanguage = detectTextLanguage(value);
    const nextSourceLang = detectedLanguage ?? (side === 'left' ? leftLang : rightLang);
    const nextTargetLang = nextSourceLang === 'zh' ? 'en' : 'zh';
    if (side === 'left') {
      setLeftText(value);
      setLeftSegments(splitIntoSegments(value));
      setLeftSourceBadge(inputBadge);
      if (detectedLanguage && (leftLang !== nextSourceLang || rightLang !== nextTargetLang)) {
        setLeftLang(nextSourceLang);
        setRightLang(nextTargetLang);
      }
    } else {
      setRightText(value);
      setRightSegments(splitIntoSegments(value));
      setRightSourceBadge(inputBadge);
      if (detectedLanguage && (rightLang !== nextSourceLang || leftLang !== nextTargetLang)) {
        setRightLang(nextSourceLang);
        setLeftLang(nextTargetLang);
      }
    }

    scheduleTranslate(side, value, {
      sourceLang: nextSourceLang,
      targetLang: nextTargetLang,
      translationMode,
      onlineProvider,
    });
  }

  function scheduleTranslate(
    sourceSide: Side,
    value: string,
    override?: {
      sourceLang?: string;
      targetLang?: string;
      translationMode?: TranslationMode;
      onlineProvider?: OnlineProvider;
    },
  ) {
    if (debounceRef.current !== null) {
      window.clearTimeout(debounceRef.current);
    }

    debounceRef.current = window.setTimeout(() => {
      const sourceLang = override?.sourceLang ?? (sourceSide === 'left' ? leftLang : rightLang);
      const targetLang = override?.targetLang ?? (sourceSide === 'left' ? rightLang : leftLang);
      const requestTranslationMode = override?.translationMode ?? translationMode;
      const requestOnlineProvider = override?.onlineProvider ?? onlineProvider;
      const pairCode = `${sourceLang}-${targetLang}`;
      const segments = splitIntoSegments(value);

      if (!value.trim()) {
        if (sourceSide === 'left') {
          setRightText('');
          setRightSegments([]);
          setRightSourceBadge(inputBadge);
        } else {
          setLeftText('');
          setLeftSegments([]);
          setLeftSourceBadge(inputBadge);
        }
        return;
      }

      if (!serviceReady) {
        setStatus(dependencyError ?? 'Translator runtime is not ready');
        return;
      }

      if (requestTranslationMode === 'offline' && !installedPairs.includes(pairCode)) {
        setStatus(`Install ${pairCode} model first`);
        return;
      }

      const revision = revisionRef.current + 1;
      revisionRef.current = revision;
      latestRequestRef.current = { revision, sourceSide, segments };
      setIsTranslating(true);
      setStatus('Translating');
      if (sourceSide === 'left') {
        setRightSourceBadge(pendingBadge);
      } else {
        setLeftSourceBadge(pendingBadge);
      }

      postToHost('translate', {
        panelSessionId,
        revision,
        sourceSide,
        sourceLang,
        targetLang,
        segments,
        translationMode: requestTranslationMode,
        onlineProvider: requestOnlineProvider,
      });
    }, 400);
  }

  function retranslateLastEditedSide(mode: TranslationMode, provider: OnlineProvider) {
    const sourceSide = lastEditedSide;
    const value = sourceSide === 'left' ? leftText : rightText;
    if (!value.trim()) {
      return;
    }

    const detectedLanguage = detectTextLanguage(value);
    const sourceLang = detectedLanguage ?? (sourceSide === 'left' ? leftLang : rightLang);
    const targetLang = sourceLang === 'zh' ? 'en' : 'zh';
    if (detectedLanguage) {
      if (sourceSide === 'left') {
        setLeftLang(sourceLang);
        setRightLang(targetLang);
      } else {
        setRightLang(sourceLang);
        setLeftLang(targetLang);
      }
    }

    scheduleTranslate(sourceSide, value, {
      sourceLang,
      targetLang,
      translationMode: mode,
      onlineProvider: provider,
    });
  }

  function installModels() {
    setIsInstalling(true);
    setStatus('Preparing model download');
    postToHost('installModels', { pairs: requiredPairs });
  }

  function swapLanguages() {
    const nextLeftLang = rightLang;
    const nextRightLang = leftLang;
    setLeftLang(nextLeftLang);
    setRightLang(nextRightLang);
    setLeftText(rightText);
    setRightText(leftText);
    setLeftSegments(rightSegments);
    setRightSegments(leftSegments);
    setLeftSourceBadge(rightSourceBadge);
    setRightSourceBadge(leftSourceBadge);
    updateActiveToken(null);
  }

  function copy(side: Side) {
    const textarea = textRefs[side].current;
    const text = textarea && textarea.selectionStart !== textarea.selectionEnd
      ? textarea.value.slice(textarea.selectionStart, textarea.selectionEnd)
      : side === 'left'
        ? leftText
        : rightText;
    postToHost('copyText', { text });
    setCopyState(side);
    window.setTimeout(() => setCopyState(null), 900);
  }

  function togglePinned() {
    postToHost('setPinned', { pinned: !panelPinned });
  }

  function changeTranslationMode(mode: TranslationMode) {
    setTranslationMode(mode);
    postToHost('setTranslationRouting', { mode, provider: onlineProvider });
    retranslateLastEditedSide(mode, onlineProvider);
  }

  function changeOnlineProvider(provider: OnlineProvider) {
    setOnlineProvider(provider);
    postToHost('setTranslationRouting', { mode: translationMode, provider });
    retranslateLastEditedSide(translationMode, provider);
  }

  function saveCredentials() {
    postToHost('setProviderCredentials', {
      provider: onlineProvider,
      appId: credentialDraft.baiduAppId,
      secret: credentialDraft.baiduSecret,
      apiKey: '',
    });
    setCredentialEditorOpen(false);
    setCredentialDraft({ baiduAppId: '', baiduSecret: '' });
  }

  function testProvider() {
    setProviderTest({ provider: onlineProvider, status: 'testing', message: '测试中' });
    postToHost('testProvider', {
      provider: onlineProvider,
      appId: credentialDraft.baiduAppId,
      secret: credentialDraft.baiduSecret,
      apiKey: '',
    });
  }

  function syncEditorScroll(sourceSide: Side) {
    if (scrollSyncRef.current) {
      return;
    }

    const source = textRefs[sourceSide].current;
    const targetSide: Side = sourceSide === 'left' ? 'right' : 'left';
    const target = textRefs[targetSide].current;
    if (!source || !target) {
      return;
    }

    const sourceMax = Math.max(0, source.scrollHeight - source.clientHeight);
    const targetMax = Math.max(0, target.scrollHeight - target.clientHeight);
    const ratio = sourceMax > 0 ? Math.min(1, Math.max(0, source.scrollTop / sourceMax)) : 0;

    scrollSyncRef.current = true;
    target.scrollTop = targetMax * ratio;
    target.scrollLeft = source.scrollLeft;
    window.requestAnimationFrame(() => {
      scrollSyncRef.current = false;
    });
  }

  function handlePanelDragStart(event: React.PointerEvent<HTMLElement>) {
    if (event.button !== 0 || isInteractiveTarget(event.target)) {
      return;
    }

    panelDragRef.current = {
      pointerId: event.pointerId,
      lastX: event.screenX,
      lastY: event.screenY,
    };
    event.currentTarget.setPointerCapture(event.pointerId);
  }

  function handlePanelDragMove(event: React.PointerEvent<HTMLElement>) {
    const drag = panelDragRef.current;
    if (!drag || drag.pointerId !== event.pointerId) {
      return;
    }

    const deltaX = event.screenX - drag.lastX;
    const deltaY = event.screenY - drag.lastY;
    drag.lastX = event.screenX;
    drag.lastY = event.screenY;
    postToHost('movePanel', { deltaX, deltaY });
  }

  function handlePanelDragEnd(event: React.PointerEvent<HTMLElement>) {
    if (panelDragRef.current?.pointerId === event.pointerId) {
      panelDragRef.current = null;
    }
  }

  function handleResizeStart(edge: string, event: React.PointerEvent<HTMLDivElement>) {
    if (event.button !== 0) {
      return;
    }

    panelResizeRef.current = {
      pointerId: event.pointerId,
      edge,
      lastX: event.screenX,
      lastY: event.screenY,
    };
    event.currentTarget.setPointerCapture(event.pointerId);
    event.preventDefault();
  }

  function handleResizeMove(event: React.PointerEvent<HTMLDivElement>) {
    const resize = panelResizeRef.current;
    if (!resize || resize.pointerId !== event.pointerId) {
      return;
    }

    const deltaX = event.screenX - resize.lastX;
    const deltaY = event.screenY - resize.lastY;
    resize.lastX = event.screenX;
    resize.lastY = event.screenY;
    postToHost('resizePanel', { edge: resize.edge, deltaX, deltaY });
  }

  function handleResizeEnd(event: React.PointerEvent<HTMLDivElement>) {
    if (panelResizeRef.current?.pointerId === event.pointerId) {
      panelResizeRef.current = null;
    }
  }

  const leftPair = `${leftLang}-${rightLang}`;
  const rightPair = `${rightLang}-${leftLang}`;
  const leftReady = installedPairs.includes(leftPair);
  const rightReady = installedPairs.includes(rightPair);
  const selectedProviderConfigured = onlineProvider === 'google'
    ? providerConfiguration.googleConfigured
    : onlineProvider === 'microsoft'
      ? providerConfiguration.microsoftConfigured
      : providerConfiguration.baiduConfigured;
  const statusKind = isTranslating ? 'busy' : isProblemStatus(status) ? 'warning' : 'ready';

  return (
    <main
      className="shell"
      data-size={sizePreset}
      style={{ '--editor-target-height': `${editorTargetHeight}px` } as React.CSSProperties}
    >
      <header
        className="topbar"
        onPointerDown={handlePanelDragStart}
        onPointerMove={handlePanelDragMove}
        onPointerUp={handlePanelDragEnd}
        onPointerCancel={handlePanelDragEnd}
      >
        <div className="brand">
          <div className="brandMark" title="TranslateBall"><Languages size={18} /></div>
        </div>

        <div className="toolbar">
          <div className={`statusPulse ${statusKind}`} title={status}>
            {isTranslating ? <RotateCw className="spin" size={16} /> : statusKind === 'warning' ? <X size={16} /> : <Check size={16} />}
          </div>
          <span className={`statusText ${statusKind}`} title={status}>{status}</span>
          <div className="modeControl" data-no-drag="true" title="Translation mode">
            {(['auto', 'online', 'offline'] as const).map((mode) => (
              <button
                className={translationMode === mode ? 'modeOption active' : 'modeOption'}
                key={mode}
                onClick={() => changeTranslationMode(mode)}
                type="button"
              >
                {mode === 'auto' ? '自动' : mode === 'online' ? '在线' : '离线'}
              </button>
            ))}
          </div>
          <label className="providerSelect" data-no-drag="true" title="Online provider">
            <select value={onlineProvider} onChange={(event) => changeOnlineProvider(normalizeOnlineProvider(event.target.value))}>
              <option value="baidu">百度</option>
              <option value="google">Google 网页</option>
              <option value="microsoft">Microsoft 网页</option>
            </select>
            <ChevronDown size={13} />
          </label>
          <button
            className={selectedProviderConfigured ? 'iconButton configured' : 'iconButton warning'}
            data-no-drag="true"
            onClick={() => setCredentialEditorOpen((value) => !value)}
            title={selectedProviderConfigured ? 'Online provider configured' : 'Configure online provider'}
            type="button"
          >
            <KeyRound size={15} />
          </button>
          <LanguageSelect value={leftLang} languages={languages} onChange={setLeftLang} />
          <button className="iconButton" onClick={swapLanguages} title="Swap languages" type="button">
            <RefreshCcw size={16} />
          </button>
          <LanguageSelect value={rightLang} languages={languages} onChange={setRightLang} />
          <button
            className={panelPinned ? 'iconButton active' : 'iconButton'}
            data-testid="pin-button"
            onClick={togglePinned}
            title={panelPinned ? 'Unpin panel' : 'Pin panel'}
            type="button"
          >
            {panelPinned ? <PinOff size={16} /> : <Pin size={16} />}
          </button>
          <button className="iconButton" onClick={() => postToHost('hidePanel', {})} title="Minimize" type="button">
            <Minimize2 size={16} />
          </button>
        </div>
      </header>

      {credentialEditorOpen && (
        <section className="credentialPanel" data-no-drag="true">
          <div>
            <strong>{onlineProvider === 'baidu' ? '百度翻译密钥' : providerLabel(onlineProvider)}</strong>
            <span>
              {onlineProvider !== 'baidu'
                ? '无需 key，实验性网页接口'
                : selectedProviderConfigured
                  ? '已保存，可重新输入覆盖'
                  : '保存在本机用户加密设置中'}
            </span>
          </div>
          {onlineProvider !== 'baidu' ? (
            <p className="providerNote">{providerLabel(onlineProvider)} 不需要 API key，失败时会回退 Argos 离线。</p>
          ) : (
            <>
              <input
                value={credentialDraft.baiduAppId}
                onChange={(event) => setCredentialDraft((draft) => ({ ...draft, baiduAppId: event.target.value }))}
                placeholder="百度 App ID"
                type="text"
              />
              <input
                value={credentialDraft.baiduSecret}
                onChange={(event) => setCredentialDraft((draft) => ({ ...draft, baiduSecret: event.target.value }))}
                placeholder="百度密钥"
                type="password"
              />
            </>
          )}
          {onlineProvider === 'baidu' && (
            <button className="installButton compact" onClick={saveCredentials} type="button">
              保存
            </button>
          )}
          <button
            className="testButton"
            disabled={providerTest.status === 'testing'}
            onClick={testProvider}
            type="button"
          >
            {providerTest.status === 'testing' ? <Loader2 className="spin" size={14} /> : <Check size={14} />}
            测试
          </button>
          <span
            className={`providerTestStatus ${providerTest.status}`}
            title={providerTest.message}
          >
            {providerTest.provider === onlineProvider && providerTest.message
              ? providerTest.message
              : selectedProviderConfigured
                ? '已保存'
                : '未配置'}
          </span>
        </section>
      )}

      {!serviceReady && (
        <section className="runtimeBanner">
          <X size={15} />
          <span>{dependencyError ?? 'Translator runtime is not ready.'}</span>
        </section>
      )}

      {serviceReady && !allRequiredModelsInstalled && (
        <section className="modelBanner">
          <div>
            <strong>Offline models required</strong>
            <span>Chinese-English and English-Chinese models download once, then run locally.</span>
          </div>
          <button className="installButton" onClick={installModels} type="button" disabled={isInstalling}>
            {isInstalling ? <Loader2 className="spin" size={16} /> : <Download size={16} />}
            Install
          </button>
        </section>
      )}

      {installProgress && (
        <div className="progressTrack">
          <span style={{ width: `${Math.round((installProgress.progress ?? 0) * 100)}%` }} />
        </div>
      )}

      <section className="workspace" data-busy={isTranslating}>
        <EditorPane
          title={languageName(languages, leftLang)}
          pairReady={leftReady}
          value={leftText}
          tokenData={leftTokenData}
          peerTokenData={rightTokenData}
          activeToken={activeToken}
          textareaRef={textRefs.left}
          side="left"
          isActiveSource={lastEditedSide === 'left'}
          copyState={copyState === 'left'}
          sourceBadge={leftSourceBadge}
          onChange={(value) => handleTextChange('left', value)}
          onCopy={() => copy('left')}
          onTokenEnter={updateActiveToken}
          onTokenLeave={() => updateActiveToken(null)}
          onScrollSync={() => syncEditorScroll('left')}
        />

        <EditorPane
          title={languageName(languages, rightLang)}
          pairReady={rightReady}
          value={rightText}
          tokenData={rightTokenData}
          peerTokenData={leftTokenData}
          activeToken={activeToken}
          textareaRef={textRefs.right}
          side="right"
          isActiveSource={lastEditedSide === 'right'}
          copyState={copyState === 'right'}
          sourceBadge={rightSourceBadge}
          onChange={(value) => handleTextChange('right', value)}
          onCopy={() => copy('right')}
          onTokenEnter={updateActiveToken}
          onTokenLeave={() => updateActiveToken(null)}
          onScrollSync={() => syncEditorScroll('right')}
        />
      </section>

      {(['n', 'e', 's', 'w', 'ne', 'se', 'sw', 'nw'] as const).map((edge) => (
        <div
          aria-hidden="true"
          className={`resizeHandle ${edge}`}
          key={edge}
          onPointerDown={(event) => handleResizeStart(edge, event)}
          onPointerMove={handleResizeMove}
          onPointerUp={handleResizeEnd}
          onPointerCancel={handleResizeEnd}
        />
      ))}
    </main>
  );
}

function LanguageSelect({
  value,
  languages,
  onChange,
}: {
  value: string;
  languages: LanguageDescriptor[];
  onChange: (value: string) => void;
}) {
  return (
    <label className="languageSelect">
      <select value={value} onChange={(event) => onChange(event.target.value)}>
        {languages.map((language) => (
          <option key={language.code} value={language.code}>
            {language.name}
          </option>
        ))}
      </select>
      <ChevronDown size={13} />
    </label>
  );
}

function ProviderBadge({ badge, side }: { badge: SourceBadge; side: Side }) {
  return (
    <div
      className={badge.fallback ? 'providerBadge fallback' : `providerBadge ${badge.state}`}
      data-provider={badge.providerId}
      data-testid={`${side}-provider-badge`}
      title={badge.label}
    >
      {badge.label}
    </div>
  );
}

function EditorPane({
  title,
  pairReady,
  value,
  tokenData,
  peerTokenData,
  activeToken,
  textareaRef,
  side,
  isActiveSource,
  copyState,
  sourceBadge,
  onChange,
  onCopy,
  onTokenEnter,
  onTokenLeave,
  onScrollSync,
}: {
  title: string;
  pairReady: boolean;
  value: string;
  tokenData: TokenSideData;
  peerTokenData: TokenSideData;
  activeToken: ActiveToken | null;
  textareaRef: React.RefObject<HTMLTextAreaElement | null>;
  side: Side;
  isActiveSource: boolean;
  copyState: boolean;
  sourceBadge: SourceBadge;
  onChange: (value: string) => void;
  onCopy: () => void;
  onTokenEnter: (token: ActiveToken) => void;
  onTokenLeave: () => void;
  onScrollSync: () => void;
}) {
  const [isEditing, setIsEditing] = useState(false);
  const displayRef = useRef<HTMLDivElement | null>(null);
  const localScrollSyncRef = useRef(false);
  const highlightPlan = useMemo(
    () => buildTokenHighlightPlan(side, activeToken, tokenData, peerTokenData),
    [activeToken, peerTokenData, side, tokenData],
  );

  function beginEditing() {
    setIsEditing(true);
    onTokenLeave();
    window.requestAnimationFrame(() => {
      textareaRef.current?.focus();
    });
  }

  function syncLocalScroll(scrollTop: number, scrollLeft: number, source: 'textarea' | 'display') {
    const textarea = textareaRef.current;
    const display = displayRef.current;
    if (!textarea || !display) {
      return;
    }

    localScrollSyncRef.current = true;
    if (source === 'textarea') {
      display.scrollTop = scrollTop;
      display.scrollLeft = scrollLeft;
    } else {
      textarea.scrollTop = scrollTop;
      textarea.scrollLeft = scrollLeft;
    }

    window.requestAnimationFrame(() => {
      localScrollSyncRef.current = false;
    });
  }

  function handleScroll() {
    if (!displayRef.current || !textareaRef.current || localScrollSyncRef.current) {
      return;
    }

    syncLocalScroll(textareaRef.current.scrollTop, textareaRef.current.scrollLeft, 'textarea');
    onScrollSync();
  }

  function handleDisplayScroll() {
    if (!displayRef.current || !textareaRef.current || localScrollSyncRef.current) {
      return;
    }

    syncLocalScroll(displayRef.current.scrollTop, displayRef.current.scrollLeft, 'display');
    onScrollSync();
  }

  function handleTokenEnter(token: TextToken) {
    if (!token.isWord) {
      return;
    }

    onTokenEnter({
      side,
      segmentId: token.segmentId,
      wordIndex: token.wordIndex,
      normalized: token.normalized,
    });
  }

  return (
    <article className="editorPane" data-side={side} data-source={isActiveSource}>
      <div className="paneHeader">
        <div>
          <strong>{title}</strong>
          <span>{pairReady ? 'offline model ready' : 'model missing'}</span>
        </div>
        <button
          className="copyButton"
          data-testid={`${side}-copy`}
          onClick={onCopy}
          title="Copy text"
          type="button"
        >
          {copyState ? <Check size={16} /> : <Clipboard size={16} />}
        </button>
      </div>

      <div className="editorSurface" data-editing={isEditing}>
        <textarea
          data-testid={`${side}-editor`}
          ref={textareaRef}
          value={value}
          spellCheck={false}
          onChange={(event) => onChange(event.target.value)}
          onBlur={() => {
            setIsEditing(false);
            onTokenLeave();
          }}
          onFocus={() => setIsEditing(true)}
          onPointerLeave={onTokenLeave}
          onScroll={handleScroll}
          placeholder={editorPlaceholders[side]}
        />
        <div
          className="textMirror"
          ref={displayRef}
          aria-hidden="true"
          onDoubleClick={beginEditing}
          onPointerDown={beginEditing}
          onPointerLeave={onTokenLeave}
          onScroll={handleDisplayScroll}
        >
          {value ? tokenData.tokens.map((token) => {
            const highlight = getTokenHighlight(token, highlightPlan);
            const className = [
              'mirrorToken',
              token.isWord ? 'word' : '',
              highlight === 'word' ? 'active' : '',
              highlight === 'segment' ? 'segmentActive' : '',
            ].filter(Boolean).join(' ');
            return (
              <span
                className={className}
                data-highlight-key={token.isWord ? highlightKeyForToken(token) : ''}
                data-normalized={token.normalized}
                data-segment-id={token.segmentId}
                data-testid={token.isWord ? `${side}-token` : undefined}
                data-word={token.isWord ? 'true' : 'false'}
                data-word-index={token.wordIndex}
                key={token.key}
                onPointerEnter={() => handleTokenEnter(token)}
                onPointerMove={() => handleTokenEnter(token)}
              >
                {token.text}
              </span>
            );
          }) : (
            <span className="displayPlaceholder">{editorPlaceholders[side]}</span>
          )}
        </div>
        <ProviderBadge badge={sourceBadge} side={side} />
      </div>
    </article>
  );
}

function postToHost(type: string, payload: unknown) {
  window.chrome?.webview?.postMessage({ type, payload });
}

function normalizeTranslationMode(mode?: string): TranslationMode {
  return mode === 'online' || mode === 'offline' ? mode : 'auto';
}

function normalizeOnlineProvider(provider?: string): OnlineProvider {
  return provider === 'google' || provider === 'microsoft' ? provider : 'baidu';
}

function normalizeProviderConfiguration(configuration?: Partial<ProviderConfiguration>): ProviderConfiguration {
  return {
    baiduConfigured: Boolean(configuration?.baiduConfigured),
    googleConfigured: Boolean(configuration?.googleConfigured),
    microsoftConfigured: configuration?.microsoftConfigured !== false,
  };
}

function badgeFromProvider(provider?: TranslationProvider | null): SourceBadge {
  if (!provider) {
    return { label: 'Argos 离线', providerId: 'argos', state: 'provider' };
  }

  const label = provider.fallbackUsed
    ? 'Argos 离线 · 在线失败回退'
    : provider.label || provider.id;
  return {
    label,
    providerId: provider.id || 'unknown',
    state: 'provider',
    fallback: Boolean(provider.fallbackUsed),
  };
}

function providerStatusText(provider?: TranslationProvider | null) {
  if (!provider) {
    return 'Synced';
  }

  return provider.fallbackUsed
    ? 'Synced with offline fallback'
    : `Synced via ${provider.label}`;
}

function providerLabel(provider: OnlineProvider) {
  return provider === 'google' ? 'Google 网页' : provider === 'microsoft' ? 'Microsoft 网页' : '百度';
}

function detectTextLanguage(text: string): 'zh' | 'en' | null {
  if (/[\u3400-\u9fff]/.test(text)) {
    return 'zh';
  }

  if (/[A-Za-z]/.test(text)) {
    return 'en';
  }

  return null;
}

function isInteractiveTarget(target: EventTarget) {
  const element = target instanceof Element ? target : null;
  return Boolean(element?.closest('button, select, option, input, textarea, a, [data-no-drag="true"]'));
}

function estimateEditorRows(leftText: string, rightText: string) {
  const countRows = (value: string) => {
    const lines = value.length ? value.split(/\r\n|\r|\n/) : [''];
    return lines.reduce((total, line) => total + Math.max(1, Math.ceil(line.length / 42)), 0);
  };

  return Math.max(4, Math.min(14, Math.max(countRows(leftText), countRows(rightText))));
}

function splitIntoSegments(text: string): Segment[] {
  const normalized = text.replace(/\r\n/g, '\n');
  const pattern = /([^。！？!?;；\n]+[。！？!?;；]?)(\n*)/g;
  const segments: Segment[] = [];
  let match: RegExpExecArray | null;
  let index = 0;

  while ((match = pattern.exec(normalized)) !== null) {
    const textValue = match[1].trim();
    if (!textValue) {
      continue;
    }

    segments.push({
      id: `seg-${index}-${hashText(textValue)}`,
      text: textValue,
      separatorAfter: match[2] || '',
    });
    index += 1;
  }

  return segments;
}

function joinSegments(translatedSegments: Segment[], sourceSegments: Segment[]) {
  return translatedSegments
    .map((segment, index) => {
      const separator = normalizeSeparator(sourceSegments[index]?.separatorAfter ?? '');
      return `${trimTranslatedSegment(segment.text)}${separator}`;
    })
    .join('')
    .trimEnd();
}

function trimTranslatedSegment(text: string) {
  return text.replace(/\s+$/g, '').replace(/^\s+/g, '');
}

function normalizeSeparator(separator: string) {
  if (!separator) {
    return ' ';
  }

  const newlineCount = separator.split('\n').length - 1;
  return '\n'.repeat(Math.max(1, newlineCount));
}

function buildTokenSideData(text: string, language: string, segmentHints: Segment[]): TokenSideData {
  const tokens: TextToken[] = [];
  const wordCounts = new Map<string, number>();
  const normalizedIndex = new Map<string, Map<string, number[]>>();
  const wordIndexes = new Map<string, number>();
  const hints = segmentHints.length ? segmentHints : [{ id: `seg-0-${hashText(text.trim())}`, text }];
  let cursor = 0;
  let fallbackSegmentId = hints[0]?.id ?? `seg-0-${hashText(text.trim())}`;

  function pushText(part: string, segmentId: string, partIndex: number) {
    if (!part) {
      return;
    }

    const pieces = tokenizeText(part, language);
    pieces.forEach((piece, pieceIndex) => {
      const currentWordIndex = wordIndexes.get(segmentId) ?? 0;
      const normalized = normalizeToken(piece.text);
      const token: TextToken = {
        key: `${segmentId}-${partIndex}-${pieceIndex}-${hashText(piece.text)}`,
        text: piece.text,
        segmentId,
        isWord: piece.isWord,
        wordIndex: piece.isWord ? currentWordIndex : -1,
        normalized,
      };
      tokens.push(token);

      if (piece.isWord) {
        wordIndexes.set(segmentId, currentWordIndex + 1);
        if (normalized) {
          const segmentIndexMap = normalizedIndex.get(segmentId) ?? new Map<string, number[]>();
          const indexes = segmentIndexMap.get(normalized) ?? [];
          indexes.push(token.wordIndex);
          segmentIndexMap.set(normalized, indexes);
          normalizedIndex.set(segmentId, segmentIndexMap);
        }
      }
    });
  }

  hints.forEach((segment, segmentIndex) => {
    if (!segment.text) {
      return;
    }

    const matchIndex = text.indexOf(segment.text, cursor);
    if (matchIndex < 0) {
      return;
    }

    if (matchIndex > cursor) {
      pushText(text.slice(cursor, matchIndex), fallbackSegmentId, segmentIndex * 2);
    }

    pushText(text.slice(matchIndex, matchIndex + segment.text.length), segment.id, segmentIndex * 2 + 1);
    fallbackSegmentId = segment.id;
    cursor = matchIndex + segment.text.length;
  });

  if (cursor < text.length) {
    pushText(text.slice(cursor), fallbackSegmentId, hints.length * 2);
  }

  wordIndexes.forEach((count, segmentId) => {
    wordCounts.set(segmentId, count);
  });

  return { tokens, wordCounts, normalizedIndex };
}

function tokenizeText(text: string, language: string): Array<{ text: string; isWord: boolean }> {
  const segmenter = getWordSegmenter(language);
  if (segmenter) {
    return Array.from(segmenter.segment(text)).map((part) => ({
      text: part.segment,
      isWord: Boolean(part.isWordLike ?? normalizeToken(part.segment)),
    }));
  }

  const pieces = text.match(/[\p{Script=Han}]+|[A-Za-z0-9]+(?:['-][A-Za-z0-9]+)?|\s+|[^\s]/gu) ?? [];
  return pieces.map((piece) => ({
    text: piece,
    isWord: /[\p{Script=Han}A-Za-z0-9]/u.test(piece),
  }));
}

function getWordSegmenter(language: string) {
  const segmenterConstructor = (Intl as unknown as { Segmenter?: unknown }).Segmenter;
  if (typeof segmenterConstructor !== 'function') {
    return null;
  }

  const locale = language === 'zh' ? 'zh-Hans' : 'en';
  const cached = wordSegmenterCache.get(locale);
  if (cached) {
    return cached;
  }

  const segmenter = new (segmenterConstructor as new (
    locale: string,
    options: { granularity: 'word' },
  ) => { segment(input: string): Iterable<{ segment: string; isWordLike?: boolean }> })(
    locale,
    { granularity: 'word' },
  );
  wordSegmenterCache.set(locale, segmenter);
  return segmenter;
}

function buildTokenHighlightPlan(
  side: Side,
  activeToken: ActiveToken | null,
  tokenData: TokenSideData,
  peerTokenData: TokenSideData,
): TokenHighlightPlan {
  if (!activeToken) {
    return null;
  }

  if (side === activeToken.side) {
    return {
      segmentId: activeToken.segmentId,
      wordIndexes: new Set([activeToken.wordIndex]),
      fallbackSegment: false,
    };
  }

  const exactMatches = tokenData.normalizedIndex.get(activeToken.segmentId)?.get(activeToken.normalized);
  if (exactMatches?.length) {
    return {
      segmentId: activeToken.segmentId,
      wordIndexes: new Set(exactMatches),
      fallbackSegment: false,
    };
  }

  if (hasReliablePeerWordMapping(activeToken, peerTokenData, tokenData)) {
    return {
      segmentId: activeToken.segmentId,
      wordIndexes: new Set([mapPeerWordIndex(activeToken, peerTokenData, tokenData)]),
      fallbackSegment: false,
    };
  }

  return {
    segmentId: activeToken.segmentId,
    wordIndexes: null,
    fallbackSegment: true,
  };
}

function getTokenHighlight(token: TextToken, plan: TokenHighlightPlan): TokenHighlight {
  if (!plan || !token.isWord || token.segmentId !== plan.segmentId) {
    return 'none';
  }

  if (plan.fallbackSegment) {
    return 'segment';
  }

  return plan.wordIndexes?.has(token.wordIndex) ? 'word' : 'none';
}

function highlightKeyForToken(token: TextToken) {
  return `match-${token.segmentId}-${token.wordIndex}`;
}

function mapPeerWordIndex(activeToken: ActiveToken, sourceData: TokenSideData, targetData: TokenSideData) {
  const exactMatches = targetData.normalizedIndex.get(activeToken.segmentId)?.get(activeToken.normalized);
  if (exactMatches?.length) {
    return exactMatches[0];
  }

  const sourceCount = Math.max(1, sourceData.wordCounts.get(activeToken.segmentId) ?? 1);
  const targetCount = Math.max(1, targetData.wordCounts.get(activeToken.segmentId) ?? 1);
  if (targetCount <= 1) {
    return 0;
  }

  const ratio = sourceCount <= 1 ? 0 : activeToken.wordIndex / (sourceCount - 1);
  return Math.max(0, Math.min(targetCount - 1, Math.round(ratio * (targetCount - 1))));
}

function hasReliablePeerWordMapping(activeToken: ActiveToken, sourceData: TokenSideData, targetData: TokenSideData) {
  const sourceCount = sourceData.wordCounts.get(activeToken.segmentId) ?? 0;
  const targetCount = targetData.wordCounts.get(activeToken.segmentId) ?? 0;
  return sourceCount > 0 && sourceCount === targetCount && activeToken.wordIndex < targetCount;
}

function normalizeToken(text: string) {
  return text.trim().toLocaleLowerCase();
}

function createPanelSessionId() {
  const cryptoApi = globalThis.crypto;
  if (typeof cryptoApi?.randomUUID === 'function') {
    return cryptoApi.randomUUID();
  }

  return `${Date.now().toString(36)}-${Math.random().toString(36).slice(2)}`;
}

function isProblemStatus(value: string) {
  return /error|failed|missing|not ready|install .*first|needs setup|invalid|unavailable/i.test(value);
}

function isSameActiveToken(left: ActiveToken | null, right: ActiveToken | null) {
  return left?.side === right?.side &&
    left?.segmentId === right?.segmentId &&
    left?.wordIndex === right?.wordIndex &&
    left?.normalized === right?.normalized;
}

function hashText(text: string) {
  let hash = 2166136261;
  for (let index = 0; index < text.length; index += 1) {
    hash ^= text.charCodeAt(index);
    hash = Math.imul(hash, 16777619);
  }
  return (hash >>> 0).toString(36);
}

function languageName(languages: LanguageDescriptor[], code: string) {
  return languages.find((language) => language.code === code)?.name ?? code;
}

createRoot(document.getElementById('app')!).render(
  <React.StrictMode>
    <App />
  </React.StrictMode>,
);
