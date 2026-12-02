export function reservePdfPreviewWindow(filename: string) {
  const target = window.open('about:blank', '_blank');
  if (!target) return null;
  target.opener = null;
  target.document.title = `${filename} Preview`;
  target.document.body.style.cssText = 'margin:0;padding:24px;font:16px system-ui;background:#f4f7f5;color:#173329';
  target.document.body.textContent = 'Opening and validating the PDF…';
  return target;
}
export function openPdfInReservedWindow(target: Window, url: string) {
  if (target.closed) return false;
  target.location.replace(`${url}#view=FitH`);
  window.setTimeout(() => URL.revokeObjectURL(url), 10 * 60 * 1000);
  return true;
}
export function showPdfPreviewWindowError(target: Window | null, message: string) {
  if (!target || target.closed) return false;
  target.document.title = 'PDF Preview Unavailable';
  target.document.body.textContent = message;
  return true;
}
