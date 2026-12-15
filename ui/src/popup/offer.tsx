import { createBatteries } from '../components/batteryRing';
import { setAttr, setClass, setHidden, setText } from '../dom';
import { t } from '../i18n';
import { Art, Spinner } from '../icons';
import type { Offer } from '../protocol';
import { createStage, stageArt } from './stage/stage';
import type { Stage } from './stage/stage';

type OfferView = {
  el: HTMLDivElement;
  connect: HTMLButtonElement;
  openMain: HTMLButtonElement;
  render: (offer: Offer) => void;
  play: () => void;
  stop: () => void;
};

export const createOfferView = (o: {
  onConnect: () => void;
  onOpenMain: () => void;
}): OfferView => {
  let name!: HTMLParagraphElement;
  let sub!: HTMLParagraphElement;
  let connect!: HTMLButtonElement;
  let connectLabel!: HTMLSpanElement;
  let openMain!: HTMLButtonElement;
  let picture!: HTMLDivElement;
  let art = Art({ model: 'pro', class: 'wp-popup__art' });
  let artModel = 'pro';
  let shown: Offer | null = null;
  const batteries = createBatteries(true);
  const el = (
    <div class="wp-popup__view">
      <div class="wp-popup__id">
        <p class="wp-popup__name" ref={name} />
        <p class="wp-popup__sub" ref={sub} />
      </div>
      <div class="wp-popup__picture" ref={picture}>
        {art}
      </div>
      {batteries.el}
      <div class="wp-popup__actions">
        <button
          type="button"
          class="wp-btn wp-btn--primary wp-btn--lg wp-btn--block"
          ref={connect}
          onclick={o.onConnect}
        >
          <Spinner class="wp-spinner--sm" />
          <span ref={connectLabel} />
        </button>
        <button
          type="button"
          class="wp-btn wp-btn--secondary wp-btn--lg wp-btn--block"
          aria-keyshortcuts="Control+O"
          l:text="popup.openMain"
          ref={openMain}
          onclick={o.onOpenMain}
        />
      </div>
    </div>
  ) as HTMLDivElement;

  let lost = false;
  const makeStage = (): Stage | null =>
    createStage(() => {
      stage = null;
      lost = true;
      if (shown) {
        showPicture(shown);
      }
    });
  let stage = makeStage();
  const showPicture = (offer: Offer): void => {
    const label = t(`art.${offer.art}`);
    if (stage && stageArt(offer.art)) {
      stage.setArt(offer.art);
      stage.setDark(document.documentElement.dataset.theme === 'dark');
      stage.setMode(
        offer.state === 'connected' || offer.state === 'battery'
          ? 'apart'
          : 'case',
      );
      setAttr(stage.el, 'aria-label', label);
      if (!stage.el.isConnected) {
        picture.replaceChildren(stage.el);
      }
      stage.prepare();

      return;
    }
    if (offer.art !== artModel) {
      artModel = offer.art;
      art = Art({ model: offer.art, class: 'wp-popup__art' });
    }
    setAttr(art, 'aria-label', label);
    if (!art.isConnected) {
      picture.replaceChildren(art);
    }
  };

  return {
    el,
    connect,
    openMain,
    play: () => {
      if (lost) {
        lost = false;
        stage = makeStage();
        if (shown) {
          showPicture(shown);
        }
      }
      stage?.play();
      setClass(el, 'is-playing', false);
      setClass(
        el,
        'is-late',
        shown?.state === 'connected' || shown?.state === 'battery',
      );
      void el.offsetWidth;
      setClass(el, 'is-playing', true);
    },
    stop: () => {
      stage?.stop();
    },
    render: (offer) => {
      shown = offer;
      showPicture(offer);
      const busy = offer.state === 'connecting';
      const card = offer.state === 'connected' || offer.state === 'battery';
      setText(name, offer.name);
      setText(
        sub,
        t(
          offer.state === 'connected'
            ? 'popup.connected'
            : offer.state === 'battery'
              ? 'popup.caseOpen'
              : 'status.elsewhere',
        ),
      );
      batteries.update(
        offer.batteries,
        { left: '', right: '' },
        offer.art === 'pro' ? 'case-pro' : 'case',
      );
      setHidden(connect, card);
      setHidden(openMain, !card);
      setAttr(openMain, 'title', t('popup.openMainHint'));
      setClass(connect, 'is-loading', busy);
      setAttr(connect, 'aria-disabled', busy ? 'true' : null);
      setText(connectLabel, t(busy ? 'popup.connecting' : 'popup.connect'));
    },
  };
};
