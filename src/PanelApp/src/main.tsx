import React, { useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react';
import { createRoot } from 'react-dom/client';
import {
  Check,
  ChevronDown,
  Clipboard,
  Download,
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
};

type SettingsState = {
  sizePreset: SizePreset;
  panelPinned: boolean;
  panelWidth: number;
  panelHeight: number;
};

type UiMessage =
  | { type: 'bootstrapState'; payload: BootstrapState }
  | { type: 'settingsChanged'; payload: SettingsState }
  | { type: 'translationResult'; payload: { revision: number; sourceSide: Side; segments: Segment[] } }
  | { type: 'translationError'; payload: { revision: number; sourceSide: Side; error: SidecarError } }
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

const requiredPairs = [
  { sourceLang: 'zh', targetLang: 'en' },
  { sourceLang: 'en', targetLang: 'zh' },
];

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

  const revisionRef = useRef(0);
  const latestRequestRef = useRef<{ revision: number; sourceSide: Side; segments: Segment[] } | null>(null);
  const debounceRef = useRef<number | null>(null);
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

  useLayoutEffect(() => {
    requestAnimationFrame(() => balanceEditorScrollSpace(textRefs.left.current, textRefs.right.current));
  }, [leftText, rightText, sizePreset]);

  useEffect(() => {
    const handler = (event: MessageEvent<UiMessage>) => {
      const message = event.data;
      switch (message.type) {
        case 'bootstrapState':
          setServiceReady(message.payload.serviceReady);
          setDependencyError(message.payload.dependencyError ?? null);
          setInstalledPairs(message.payload.installedPairs ?? []);
          setLanguages(message.payload.languages?.length ? message.payload.languages : defaultLanguages);
          setStatus(message.payload.serviceReady ? 'Local translator ready' : 'Translator runtime needs setup');
          break;
        case 'settingsChanged':
          setPanelPinned(Boolean(message.payload.panelPinned));
          setSizePreset(message.payload.sizePreset === 'mini' ? 'mini' : 'compact');
          break;
        case 'translationResult':
          if (!latestRequestRef.current || latestRequestRef.current.revision !== message.payload.revision) {
            return;
          }
          setIsTranslating(false);
          applyTranslationResult(message.payload.sourceSide, message.payload.segments);
          setStatus('Synced');
          break;
        case 'translationError':
          if (!latestRequestRef.current || latestRequestRef.current.revision !== message.payload.revision) {
            return;
          }
          setIsTranslating(false);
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
    postToHost('ready', {});
    return () => window.chrome?.webview?.removeEventListener('message', handler);
  }, []);

  function applyTranslationResult(sourceSide: Side, translatedSegments: Segment[]) {
    const sourceSegments = latestRequestRef.current?.sourceSide === sourceSide
      ? latestRequestRef.current.segments
      : translatedSegments;
    const translatedText = joinSegments(translatedSegments, sourceSegments);
    if (sourceSide === 'left') {
      setRightText(translatedText);
      setRightSegments(translatedSegments);
    } else {
      setLeftText(translatedText);
      setLeftSegments(translatedSegments);
    }
  }

  function handleTextChange(side: Side, value: string) {
    setActiveToken(null);
    setLastEditedSide(side);
    if (side === 'left') {
      setLeftText(value);
      setLeftSegments(splitIntoSegments(value));
    } else {
      setRightText(value);
      setRightSegments(splitIntoSegments(value));
    }

    scheduleTranslate(side, value);
  }

  function scheduleTranslate(sourceSide: Side, value: string) {
    if (debounceRef.current !== null) {
      window.clearTimeout(debounceRef.current);
    }

    debounceRef.current = window.setTimeout(() => {
      const sourceLang = sourceSide === 'left' ? leftLang : rightLang;
      const targetLang = sourceSide === 'left' ? rightLang : leftLang;
      const pairCode = `${sourceLang}-${targetLang}`;
      const segments = splitIntoSegments(value);

      if (!value.trim()) {
        if (sourceSide === 'left') {
          setRightText('');
          setRightSegments([]);
        } else {
          setLeftText('');
          setLeftSegments([]);
        }
        return;
      }

      if (!serviceReady) {
        setStatus(dependencyError ?? 'Translator runtime is not ready');
        return;
      }

      if (!installedPairs.includes(pairCode)) {
        setStatus(`Install ${pairCode} model first`);
        return;
      }

      const revision = revisionRef.current + 1;
      revisionRef.current = revision;
      latestRequestRef.current = { revision, sourceSide, segments };
      setIsTranslating(true);
      setStatus('Translating');

      postToHost('translate', {
        revision,
        sourceSide,
        sourceLang,
        targetLang,
        segments,
      });
    }, 400);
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
    setActiveToken(null);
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

    balanceEditorScrollSpace(textRefs.left.current, textRefs.right.current);
    const sourceMax = Math.max(0, source.scrollHeight - source.clientHeight);
    const targetMax = Math.max(0, target.scrollHeight - target.clientHeight);
    const ratio = sourceMax > 0 ? source.scrollTop / sourceMax : 0;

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
          <div className="brandMark"><Languages size={18} /></div>
          <div>
            <strong>TranslateBall</strong>
            <span>{status}</span>
          </div>
        </div>

        <div className="toolbar">
          <div className={isTranslating ? 'statusPulse busy' : 'statusPulse'} title={status}>
            {isTranslating ? <RotateCw className="spin" size={16} /> : <Check size={16} />}
          </div>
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
          onChange={(value) => handleTextChange('left', value)}
          onCopy={() => copy('left')}
          onTokenEnter={setActiveToken}
          onTokenLeave={() => setActiveToken(null)}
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
          onChange={(value) => handleTextChange('right', value)}
          onCopy={() => copy('right')}
          onTokenEnter={setActiveToken}
          onTokenLeave={() => setActiveToken(null)}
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
  onChange: (value: string) => void;
  onCopy: () => void;
  onTokenEnter: (token: ActiveToken) => void;
  onTokenLeave: () => void;
  onScrollSync: () => void;
}) {
  const mirrorRef = useRef<HTMLDivElement | null>(null);

  function handleScroll() {
    if (!mirrorRef.current || !textareaRef.current) {
      return;
    }

    mirrorRef.current.scrollTop = textareaRef.current.scrollTop;
    mirrorRef.current.scrollLeft = textareaRef.current.scrollLeft;
    onScrollSync();
  }

  function handlePointerMove(event: React.PointerEvent<HTMLTextAreaElement>) {
    if (!mirrorRef.current) {
      return;
    }

    const tokenElement = document
      .elementsFromPoint(event.clientX, event.clientY)
      .find((element) =>
        element instanceof HTMLElement &&
        mirrorRef.current?.contains(element) &&
        element.dataset.testid === `${side}-token` &&
        element.dataset.word === 'true',
      ) as HTMLElement | undefined;

    if (!tokenElement) {
      onTokenLeave();
      return;
    }

    const wordIndex = Number(tokenElement.dataset.wordIndex);
    if (!Number.isFinite(wordIndex)) {
      onTokenLeave();
      return;
    }

    onTokenEnter({
      side,
      segmentId: tokenElement.dataset.segmentId ?? '',
      wordIndex,
      normalized: tokenElement.dataset.normalized ?? '',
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

      <div className="editorSurface">
        <textarea
          data-testid={`${side}-editor`}
          ref={textareaRef}
          value={value}
          spellCheck={false}
          onChange={(event) => onChange(event.target.value)}
          onPointerLeave={onTokenLeave}
          onPointerMove={handlePointerMove}
          onScroll={handleScroll}
          placeholder={side === 'left' ? '输入中文...' : 'Type English...'}
        />
        <div className="textMirror" ref={mirrorRef} aria-hidden="true">
          {tokenData.tokens.map((token) => {
            const active = isTokenActive(side, token, tokenData, peerTokenData, activeToken);
            return (
              <span
                className={active ? 'mirrorToken word active' : token.isWord ? 'mirrorToken word' : 'mirrorToken'}
                data-highlight-key={token.isWord ? highlightKeyForToken(token) : ''}
                data-normalized={token.normalized}
                data-segment-id={token.segmentId}
                data-testid={token.isWord ? `${side}-token` : undefined}
                data-word={token.isWord ? 'true' : 'false'}
                data-word-index={token.wordIndex}
                key={token.key}
                onMouseEnter={() => {
                  if (token.isWord) {
                    onTokenEnter({
                      side,
                      segmentId: token.segmentId,
                      wordIndex: token.wordIndex,
                      normalized: token.normalized,
                    });
                  }
                }}
                onMouseLeave={onTokenLeave}
              >
                {token.text}
              </span>
            );
          })}
        </div>
      </div>
    </article>
  );
}

function postToHost(type: string, payload: unknown) {
  window.chrome?.webview?.postMessage({ type, payload });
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

function balanceEditorScrollSpace(left: HTMLTextAreaElement | null, right: HTMLTextAreaElement | null) {
  if (!left || !right) {
    return;
  }

  const leftSurface = left.closest('.editorSurface') as HTMLElement | null;
  const rightSurface = right.closest('.editorSurface') as HTMLElement | null;

  leftSurface?.style.removeProperty('--scroll-spacer');
  rightSurface?.style.removeProperty('--scroll-spacer');

  const leftRange = Math.max(0, left.scrollHeight - left.clientHeight);
  const rightRange = Math.max(0, right.scrollHeight - right.clientHeight);
  const maxRange = Math.max(leftRange, rightRange);
  leftSurface?.style.setProperty('--scroll-spacer', `${Math.max(0, maxRange - leftRange)}px`);
  rightSurface?.style.setProperty('--scroll-spacer', `${Math.max(0, maxRange - rightRange)}px`);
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
  const segmenterConstructor = (Intl as unknown as { Segmenter?: unknown }).Segmenter;
  if (typeof segmenterConstructor === 'function') {
    const segmenter = new (segmenterConstructor as new (
      locale: string,
      options: { granularity: 'word' },
    ) => { segment(input: string): Iterable<{ segment: string; isWordLike?: boolean }> })(
      language === 'zh' ? 'zh-Hans' : 'en',
      { granularity: 'word' },
    );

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

function isTokenActive(
  side: Side,
  token: TextToken,
  tokenData: TokenSideData,
  peerTokenData: TokenSideData,
  activeToken: ActiveToken | null,
) {
  if (!activeToken || !token.isWord || token.segmentId !== activeToken.segmentId) {
    return false;
  }

  if (side === activeToken.side) {
    return token.wordIndex === activeToken.wordIndex;
  }

  return token.wordIndex === mapPeerWordIndex(activeToken, peerTokenData, tokenData);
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

function normalizeToken(text: string) {
  return text.trim().toLocaleLowerCase();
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
