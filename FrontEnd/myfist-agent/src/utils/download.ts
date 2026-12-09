/** 统一把 Blob 落成浏览器下载，避免每处重复一遍 a[download] 样板。 */
export function downloadBlob(blob: Blob, fileName: string) {
  const url = URL.createObjectURL(blob)
  const link = document.createElement('a')
  link.href = url
  link.download = fileName
  document.body.appendChild(link)
  link.click()
  link.remove()
  window.setTimeout(() => URL.revokeObjectURL(url), 1000)
}

/** 文件名里不能出现的字符，导出时统一换成下划线。 */
export function sanitizeFileName(name: string, fallback: string) {
  const safe = name
    .replace(/[<>:"/\\|?*\u0000-\u001f]/g, '_')
    .trim()
    .replace(/[. ]+$/g, '')
    .slice(0, 80)
  return safe || fallback
}
