import { applyCommon } from '../common';
import { createAnnouncer, createFrame, setAttr, setHidden } from '../dom';
import { listen, post } from '../host';
import { t } from '../i18n';
import { Icon } from '../icons';
import type { HostToPopup, Offer, OfferState } from '../protocol';
import { createOfferView } from './offer';
import { createOfferList } from './offerList';

type View = 'none' | OfferState | 'multi';
type Card = { state: OfferState; timer: number };

const CARD_MS = 12_000;
const CARDS = new Set<View>(['connected', 'battery']);

let ready = false;
let offers: Offer[] = [];
let view: View = 'none';
let dev: Offer | null = null;
let seen = new Map<string, string>();
let cards = new Map<string, Card>();
let announceText = '';
let lastHeight = 0;
let visible = false;
let playing = false;

const dismiss = (): void => {
  if (view === 'connecting') {
    post({ type: 'popupCancel' });
  }
  const ids = view === 'multi' ? offers.map((o) => o.id) : dev ? [dev.id] : [];
  if (ids.length > 0) {
    post({ type: 'popupDismiss', ids });
  }
};
const openMain = (): void => {
  post({ type: 'popupOpenMain' });
  dismiss();
};

const offerView = createOfferView({
  onConnect: () => {
    if (view === 'offer' && dev) {
      post({ type: 'popupConnect', id: dev.id });
    }
  },
  onOpenMain: openMain,
});
const list = createOfferList({
  onPick: (id) => {
    post({ type: 'popupConnect', id });
  },
  onNotNow: dismiss,
});

let card!: HTMLDivElement;
let failed!: HTMLDivElement;
let retry!: HTMLButtonElement;
let announce!: HTMLDivElement;
const root = (
  <div class="wp-popup" role="dialog" hidden ref={card}>
    {offerView.el}
    {list.el}
    <div class="wp-popup__view" hidden ref={failed}>
      <span class="wp-popup__fail wp-popup__mark">
        <Icon name="warning" class="wp-icon--lg" />
      </span>
      <div role="alert">
        <p class="wp-popup__name" l:text="popup.failedTitle" />
        <p class="wp-popup__sub" l:text="popup.failedBody" />
      </div>
      <div class="wp-popup__actions">
        <button
          type="button"
          class="wp-btn wp-btn--primary wp-btn--lg wp-btn--block"
          l:text="popup.tryAgain"
          ref={retry}
          onclick={() => {
            if (dev) {
              post({ type: 'popupConnect', id: dev.id });
            }
          }}
        />
        <button
          type="button"
          class="wp-btn wp-btn--subtle wp-btn--block"
          l:text="popup.notNow"
          onclick={dismiss}
        />
      </div>
    </div>
    <button
      type="button"
      class="wp-iconbtn wp-popup__close"
      l:aria-label="popup.close"
      onclick={dismiss}
    >
      <Icon name="close" />
    </button>
    <div class="wp-sr" role="status" ref={announce} />
  </div>
);
document.body.append(root);
const announcer = createAnnouncer(announce);

const describe = (offer: Offer): string =>
  t(
    offer.state === 'connected'
      ? 'popup.connectedA11y'
      : offer.state === 'battery'
        ? 'popup.caseA11y'
        : 'popup.nearbyA11y',
    { name: offer.name },
  );

const timeCards = (next: Offer[]): void => {
  const kept = new Map<string, Card>();
  for (const { id, state } of next) {
    const known = cards.get(id);
    if (known?.state === state) {
      kept.set(id, known);
      cards.delete(id);
    } else if (CARDS.has(state)) {
      const timer = window.setTimeout(() => {
        post({ type: 'popupDismiss', ids: [id] });
      }, CARD_MS);
      kept.set(id, { state, timer });
    }
  }
  for (const { timer } of cards.values()) {
    clearTimeout(timer);
  }
  cards = kept;
};

const setOffers = (next: Offer[]): void => {
  timeCards(next);
  offers = [];
  let active: Offer | null = null;
  let battery: Offer | null = null;
  for (const o of next) {
    if (o.state === 'battery') {
      battery ??= o;
      continue;
    }
    offers.push(o);
    if (!active && o.state !== 'offer') {
      active = o;
    }
  }
  if (battery && offers.length === 0) {
    offers.push(battery);
    active = battery;
  }
  const now = new Map<string, string>();
  for (const o of offers) {
    const text = describe(o);
    now.set(o.id, text);
    if (seen.get(o.id) !== text) {
      announceText = text;
    }
  }
  seen = now;
  dev = active ?? (offers.length === 1 ? offers[0] : null);
  view = active
    ? active.state
    : offers.length === 1
      ? 'offer'
      : offers.length > 1
        ? 'multi'
        : 'none';
};

const playWhileSeen = (): void => {
  const seen =
    visible && view !== 'none' && view !== 'multi' && view !== 'failed';
  if (seen !== playing) {
    playing = seen;
    if (seen) {
      offerView.play();
    } else {
      offerView.stop();
    }
  }
};

const render = (): void => {
  if (!ready) {
    return;
  }
  setHidden(card, view === 'none');
  setHidden(
    offerView.el,
    view === 'none' || view === 'multi' || view === 'failed',
  );
  setHidden(list.el, view !== 'multi');
  setHidden(failed, view !== 'failed');
  if (announceText) {
    const text = announceText;
    announceText = '';
    announcer(text);
  }
  if (view === 'multi') {
    list.render(offers);
    setAttr(card, 'aria-label', t('popup.multiTitle'));

    return;
  }
  if (!dev) {
    return;
  }
  setAttr(card, 'aria-label', describe(dev));
  if (view !== 'failed') {
    offerView.render(dev);
  }
};
const update = (): void => {
  render();
  if (ready) {
    playWhileSeen();
  }
};
const schedule = createFrame(update);

const onMessage = (msg: HostToPopup): void => {
  applyCommon(msg, onMessage);
  if (msg.type === 'init' || msg.type === 'visibility') {
    visible = msg.visible;
  }
  switch (msg.type) {
    case 'init':
      setOffers(msg.offers);
      ready = true;
      break;
    case 'offers':
      setOffers(msg.offers);
      break;
    case 'focus':
      requestAnimationFrame(() => {
        const target =
          view === 'multi'
            ? list.first()
            : view === 'failed'
              ? retry
              : CARDS.has(view)
                ? offerView.openMain
                : offerView.connect;
        target?.focus();
      });
      break;
    case 'visibility':
      update();

      return;
    default:
      break;
  }
  schedule();
};
listen<HostToPopup>(onMessage);

document.addEventListener('keydown', (e) => {
  if (e.key === 'Escape') {
    dismiss();
  } else if (
    e.ctrlKey &&
    !e.altKey &&
    !e.shiftKey &&
    e.key.toLowerCase() === 'o' &&
    CARDS.has(view)
  ) {
    e.preventDefault();
    openMain();
  }
});

new ResizeObserver((entries) => {
  const height = Math.ceil(entries[0].borderBoxSize[0].blockSize);
  if (height !== lastHeight) {
    lastHeight = height;
    post({ type: 'popupSize', height });
  }
}).observe(card);

post({ type: 'ready', page: 'popup' });
