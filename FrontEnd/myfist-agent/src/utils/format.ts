/** 把字节数转成人类可读的大小，列表里展示用。 */
export function formatSize(size: number) {
  if (size <= 0) return '0 B'
  if (size < 1024 * 1024) return `${Math.max(1, Math.round(size / 1024))} KB`
  if (size < 1024 ** 3) return `${(size / 1024 / 1024).toFixed(1)} MB`
  return `${(size / 1024 ** 3).toFixed(2)} GB`
}
