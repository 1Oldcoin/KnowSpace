import { ref, watch } from 'vue'
import { searchKnowledgeBase } from '../services/api'
import type { SemanticSearchResult } from '../services/api'
import type { Ref } from 'vue'

/** 输入停顿多久后才发语义检索：太短会把每个字都打成一次请求。 */
const SEARCH_DEBOUNCE_MS = 450
/** 少于两个字不做语义检索：结果噪声太大。 */
const MIN_QUERY_LENGTH = 2

/** 全局搜索：顶栏输入、浮层联想与语义检索。 */
export function useSearch(options: {
  activeKnowledgeBaseId: Ref<string>
  apiOnline: Ref<boolean>
  /** 侧栏展开时不抢焦点。 */
  isSidebarOpen: () => boolean
  /** 点「回车」跳到资料页。 */
  goToMaterials: () => void
}) {
  const searchQuery = ref('')
  const isSearchOpen = ref(false)
  const semanticResults = ref<SemanticSearchResult[]>([])
  const isSemanticLoading = ref(false)
  let searchTimer: ReturnType<typeof setTimeout> | undefined
  let semanticRequestVersion = 0

  function clearResults() {
    semanticRequestVersion++
    semanticResults.value = []
    isSemanticLoading.value = false
  }

  async function runSemanticSearch(query: string) {
    const knowledgeBaseId = options.activeKnowledgeBaseId.value
    const version = ++semanticRequestVersion
    if (!options.apiOnline.value || !knowledgeBaseId || query.trim().length < MIN_QUERY_LENGTH) {
      semanticResults.value = []
      isSemanticLoading.value = false
      return
    }
    isSemanticLoading.value = true
    try {
      const results = await searchKnowledgeBase(query.trim(), knowledgeBaseId, 5)
      if (version === semanticRequestVersion) semanticResults.value = results
    } catch {
      if (version === semanticRequestVersion) semanticResults.value = []
    } finally {
      if (version === semanticRequestVersion) isSemanticLoading.value = false
    }
  }

  function openSearch() {
    if (options.isSidebarOpen()) return
    if (isSearchOpen.value) return
    isSearchOpen.value = true
    if (searchQuery.value.trim().length >= MIN_QUERY_LENGTH) void runSemanticSearch(searchQuery.value)
  }

  function closeSearch() {
    isSearchOpen.value = false
    if (searchTimer) clearTimeout(searchTimer)
  }

  function submitSearch() {
    const query = searchQuery.value
    if (query.trim()) {
      options.goToMaterials()
      searchQuery.value = query
    }
    closeSearch()
  }

  watch(searchQuery, (value) => {
    if (searchTimer) clearTimeout(searchTimer)
    if (!isSearchOpen.value) return
    if (value.trim().length < MIN_QUERY_LENGTH) {
      clearResults()
      return
    }
    searchTimer = setTimeout(() => void runSemanticSearch(value), SEARCH_DEBOUNCE_MS)
  })

  // 换库就清掉联想结果：旧库的命中对新库没有意义。
  watch(options.activeKnowledgeBaseId, () => clearResults())

  /** 释放仍在等待的防抖定时器。 */
  function disposeSearch() {
    if (searchTimer) clearTimeout(searchTimer)
    searchTimer = undefined
  }

  return {
    searchQuery,
    isSearchOpen,
    semanticResults,
    isSemanticLoading,
    openSearch,
    closeSearch,
    submitSearch,
    runSemanticSearch,
    disposeSearch,
  }
}
