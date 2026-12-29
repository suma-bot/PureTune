// Shared 24-unit geometry for both playback surfaces.
const shapes = {
  play: 'M 5.6,4.8 C 5.6,3.4 7.1,2.6 8.3,3.3 L 19.9,10.5 C 21.0,11.2 21.0,12.8 19.9,13.5 L 8.3,20.7 C 7.1,21.4 5.6,20.6 5.6,19.2 Z',
  pause: 'M 4.2,5.0 C 4.2,4.0 5.0,3.2 6.0,3.2 L 8.4,3.2 C 9.4,3.2 10.2,4.0 10.2,5.0 L 10.2,19.0 C 10.2,20.0 9.4,20.8 8.4,20.8 L 6.0,20.8 C 5.0,20.8 4.2,20.0 4.2,19.0 Z M 13.8,5.0 C 13.8,4.0 14.6,3.2 15.6,3.2 L 18.0,3.2 C 19.0,3.2 19.8,4.0 19.8,5.0 L 19.8,19.0 C 19.8,20.0 19.0,20.8 18.0,20.8 L 15.6,20.8 C 14.6,20.8 13.8,20.0 13.8,19.0 Z',
  next: 'M 1.5,6.2 C 1.5,4.8 3.0,4.0 4.2,4.8 L 11.4,10.5 C 12.3,11.2 12.3,12.8 11.4,13.5 L 4.2,19.2 C 3.0,20.0 1.5,19.2 1.5,17.8 Z',
};

type Kind = keyof typeof shapes | 'prev';

// Animate numbers on the vector itself instead of resampling a cached icon layer.
const arrow = (x: number, scale = 1, opacity = 1) => ({
  '--glyph-x': x + 'px', '--glyph-scale': scale, '--glyph-alpha': opacity,
});
const rest = [arrow(-10.5, .35, 0), arrow(0), arrow(10.5)];
const relay = [
  [rest[0], arrow(.36, 1.055), rest[1]],
  [rest[1], rest[2]],
  [rest[2], arrow(21, .35, 0)],
];

export function TransportGlyph({kind, size = 15}: {kind: Kind; size?: number}) {
  const skip = kind === 'prev' || kind === 'next';
  const scale = skip ? 1.04 : 1.06;
  // Convert the optical offset to viewBox units before the group scale.
  const shift = size === 32 ? 1.2 * 24 / (size * scale) : 0;
  return (
    <svg width={size} height={size} viewBox="0 0 24 24" fill="currentColor" aria-hidden="true" overflow="visible">
      <g className="transport-ink">
        <g transform={`translate(12 12) scale(${kind === 'prev' ? -scale : scale} ${scale}) translate(-12 -12)`}>
          {skip ? rest.map((position, i) => (
            <path key={i} d={shapes.next} className="transport-arrow" style={position as React.CSSProperties} />
          )) : (['play', 'pause'] as const).map(icon => (
            <path key={icon} d={shapes[icon]} className="transport-symbol" style={{
              '--glyph-x': (icon === 'play' ? shift : 0) + 'px',
              '--glyph-scale': kind === icon ? 1 : .55,
              '--glyph-alpha': kind === icon ? 1 : 0,
            } as React.CSSProperties} />
          ))}
        </g>
      </g>
    </svg>
  );
}

function restart(node: Element, frames: Keyframe[], duration: number, easing = 'ease-out') {
  node.getAnimations().forEach(animation => animation.cancel());
  node.animate(frames, {duration, easing});
}

export function GalleryTransport({kind, onClick}: {kind: Kind; onClick: () => void}) {
  const skip = kind === 'prev' || kind === 'next';
  const title = {prev: '上一首', next: '下一首', play: '播放', pause: '暂停'}[kind];
  return (
    <button title={title} className={`gallery-key relative grid place-items-center rounded-full cursor-pointer ${skip ? 'size-[50px]' : 'size-[60px]'}`}
      onPointerDown={event => {
        if (event.button !== 0) return;
        const button = event.currentTarget;
        button.querySelector('.transport-ink')!.getAnimations().forEach(animation => {
          if (!(animation instanceof CSSTransition)) animation.cancel();
        });
        button.firstElementChild!.getAnimations().forEach(animation => animation.cancel());
      }}
      onPointerUp={event => {
        if (event.button !== 0) return;
        restart(event.currentTarget.firstElementChild!, [
          {transform: 'scale(.75)', opacity: .22}, {transform: 'scale(1.12)', opacity: 0},
        ], 420);
      }}
      onClick={event => {
        const button = event.currentTarget;
        const svg = button.querySelector('svg')!;
        restart(svg.querySelector('.transport-ink')!, [
          {'--glyph-scale': .8, easing: 'ease-out'},
          {'--glyph-scale': 1.09, offset: .36, easing: 'cubic-bezier(.22,.7,.36,1)'},
          {'--glyph-scale': 1},
        ], 420, 'linear');
        if (skip) {
          const push = kind === 'prev' ? -4 : 4;
          restart(button, [
            {'--glyph-x': '0px'}, {'--glyph-x': push + 'px', offset: .3},
            {'--glyph-x': '0px'},
          ], 320, 'cubic-bezier(.24,.65,.38,1)');
          svg.querySelectorAll('path').forEach((path, i) =>
            restart(path, relay[i], 320, 'cubic-bezier(.22,.82,.36,1)'));
        }
        onClick();
      }}>
      <span aria-hidden="true" className="absolute inset-0 bg-white rounded-full opacity-0 pointer-events-none" />
      <TransportGlyph kind={kind} size={skip ? 24 : 32} />
    </button>
  );
}
