// Preserve signed parameters and unknown hosts byte-for-byte.
export function resizeCoverUrl(url: string, size: 120 | 360 | 800): string {
  if (!url || !/^https?:\/\//i.test(url)) return url;
  const end = url.indexOf('#');
  const base = end < 0 ? url : url.slice(0, end);
  const hash = end < 0 ? '' : url.slice(end);
  const param = (key: string, value: string) => {
    const pattern = new RegExp('([?&])' + key + '=[^&]*', 'i');
    return (pattern.test(base) ? base.replace(pattern, '$1' + key + '=' + value)
      : base + (base.includes('?') ? '&' : '?') + key + '=' + value) + hash;
  };
  if (/^https?:\/\/(?:[a-z0-9-]+\.)*music\.126\.net\//i.test(url))
    return param('param', size + 'y' + size);
  if (/^https?:\/\/localart\.puretune\.local\//i.test(url)) return param('w', String(size));
  if (/^https?:\/\/(?:[a-z0-9-]+\.)*y\.gtimg\.cn\//i.test(url)) {
    const pixels = size === 120 ? 150 : size === 360 ? 300 : 500;
    const tier = size === 800 && window.devicePixelRatio > 1.25 ? 800
      : size === 360 && window.devicePixelRatio > 1.7 ? 500 : pixels;
    return url.replace(/T002R\d+x\d+M000/, 'T002R' + tier + 'x' + tier + 'M000');
  }
  return url;
}
