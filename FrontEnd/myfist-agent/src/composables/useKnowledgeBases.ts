import { computed, ref } from 'vue'
import {
  createKnowledgeBase as createKnowledgeBaseApi,
  createTopic as createTopicApi,
  deleteKnowledgeBase as deleteKnowledgeBaseApi,
  deleteTopic as deleteTopicApi,
  listKnowledgeBases,
  listTopics,
  updateTopic as updateTopicApi,
} from '../services/api'
import type { KnowledgeBase, Topic } from '../services/api'
import { confirmAction, promptText } from '../services/dialog'
import { markApiOffline } from './useApiStatus'
import { showToast } from './useToast'

const ACTIVE_KB_STORAGE_KEY = 'myfirstmafagent.activeKnowledgeBaseId'

/** 切换知识库后需要重载的其它模块（资料 / 笔记 / 问答）。 */
type KnowledgeBaseChangeHandler = (knowledgeBaseId: string) => void | Promise<void>

/**
 * 知识库与专题。
 *
 * 切换知识库会牵连资料、笔记、问答三块状态，但本 composable 不能反过来依赖它们
 * （否则形成循环 import）。所以这里只提供订阅点，由组装层注册各自的「重置 + 重载」。
 */
export function useKnowledgeBases(options: { navigateToMaterials: () => void }) {
  const knowledgeBases = ref<KnowledgeBase[]>([])
  const activeKnowledgeBaseId = ref('')
  const topics = ref<Topic[]>([])
  const activeTopicId = ref('')

  const changeHandlers: KnowledgeBaseChangeHandler[] = []
  const topicRemovedHandlers: Array<(topicId: string) => void> = []

  const knowledgeBaseNameMap = computed<Record<string, string>>(() =>
    Object.fromEntries(knowledgeBases.value.map(item => [item.id, item.name])))

  /** 注册「知识库已切换」回调；返回取消订阅函数。 */
  function onKnowledgeBaseChange(handler: KnowledgeBaseChangeHandler) {
    changeHandlers.push(handler)
    return () => {
      const index = changeHandlers.indexOf(handler)
      if (index >= 0) changeHandlers.splice(index, 1)
    }
  }

  /** 注册「专题已删除」回调：资料列表要跟着把归到该专题的条目移回未分类。 */
  function onTopicRemoved(handler: (topicId: string) => void) {
    topicRemovedHandlers.push(handler)
  }

  /**
   * 读取知识库列表并切到上次使用的库。
   *
   * @returns 是否成功拿到列表；失败时由调用方决定要不要在恢复在线后重试。
   */
  async function loadKnowledgeBases(): Promise<boolean> {
    try {
      knowledgeBases.value = await listKnowledgeBases()
      const savedId = window.localStorage.getItem(ACTIVE_KB_STORAGE_KEY)
      const selected = knowledgeBases.value.find(item => item.id === savedId) ?? knowledgeBases.value[0]
      if (selected) await changeKnowledgeBase(selected.id)
      return true
    } catch (error) {
      markApiOffline()
      showToast(error instanceof Error ? error.message : '无法读取知识库。')
      return false
    }
  }

  /**
   * 切换当前知识库。
   *
   * 先落 activeKnowledgeBaseId 再清各处状态：各模块的异步返回都靠「id 是否仍是当前的」
   * 判断结果是否作废，提前改 id 能让在途请求立刻失效，不会把旧库的数据写进新库。
   */
  async function changeKnowledgeBase(id: string) {
    if (!knowledgeBases.value.some(item => item.id === id) || activeKnowledgeBaseId.value === id) return
    activeKnowledgeBaseId.value = id
    window.localStorage.setItem(ACTIVE_KB_STORAGE_KEY, id)
    topics.value = []
    activeTopicId.value = ''
    await loadTopics(id)
    await Promise.all(changeHandlers.map(handler => handler(id)))
  }

  /**
   * 导入知识库包之后：新知识库并不在内存列表里，必须先重新拉一次列表，再切过去。
   * 资料还在后台解析，所以这里直接切到「我的资料」让用户看到进度，而不是停在设置页。
   */
  async function onKnowledgeBaseImported(knowledgeBaseId: string) {
    try {
      knowledgeBases.value = await listKnowledgeBases()
    } catch {
      // 列表刷新失败不影响切换：下面如果找不到这个库，changeKnowledgeBase 会安静返回。
    }
    await changeKnowledgeBase(knowledgeBaseId)
    options.navigateToMaterials()
    showToast('知识库已导入，资料正在后台解析。')
  }

  async function loadTopics(knowledgeBaseId = activeKnowledgeBaseId.value) {
    if (!knowledgeBaseId) {
      topics.value = []
      return
    }
    try {
      const list = await listTopics(knowledgeBaseId)
      if (knowledgeBaseId === activeKnowledgeBaseId.value) topics.value = list
    } catch {
      if (knowledgeBaseId === activeKnowledgeBaseId.value) topics.value = []
    }
  }

  async function requestCreateTopic() {
    const knowledgeBaseId = activeKnowledgeBaseId.value
    if (!knowledgeBaseId) {
      showToast('请先选择一个知识库。')
      return
    }
    const name = (await promptText({
      title: '新建专题',
      message: '把散落的资料收进一个主题里。',
      label: '专题名称',
      placeholder: '例如：插件体系',
      maxLength: 50,
      confirmText: '创建'
    }))?.trim()
    if (!name) return
    if (name.length > 50) {
      showToast('专题名称不能超过 50 个字符。')
      return
    }
    const colors = ['lavender', 'mint', 'peach', 'blue', 'rose', 'sage']
    try {
      const topic = await createTopicApi(knowledgeBaseId, name, colors[topics.value.length % colors.length])
      if (knowledgeBaseId !== activeKnowledgeBaseId.value) return
      topics.value = [...topics.value, topic]
      showToast(`已创建专题“${topic.name}”。`)
    } catch (error) {
      showToast(error instanceof Error ? error.message : '创建专题失败。')
    }
  }

  async function renameTopic(topic: Topic) {
    const knowledgeBaseId = activeKnowledgeBaseId.value
    if (!knowledgeBaseId) return
    const name = (await promptText({
      title: '重命名专题',
      label: '专题名称',
      value: topic.name,
      maxLength: 50,
      confirmText: '保存'
    }))?.trim()
    if (name === undefined) return
    if (!name || name.length > 50) {
      showToast('专题名称必填且不能超过 50 个字符。')
      return
    }
    try {
      const updated = await updateTopicApi(knowledgeBaseId, topic.id, name, topic.color)
      if (knowledgeBaseId !== activeKnowledgeBaseId.value) return
      topics.value = topics.value.map(item => item.id === topic.id ? updated : item)
      showToast('专题名称已更新。')
    } catch (error) {
      showToast(error instanceof Error ? error.message : '重命名专题失败。')
    }
  }

  async function removeTopic(topic: Topic) {
    const knowledgeBaseId = activeKnowledgeBaseId.value
    if (!knowledgeBaseId) return
    if (!(await confirmAction({
      title: '删除专题',
      message: `确定删除“${topic.name}”吗？其中的资料会移回“未分类”，不会被删除。`,
      confirmText: '删除',
      tone: 'danger'
    }))) return
    try {
      await deleteTopicApi(knowledgeBaseId, topic.id)
      if (knowledgeBaseId !== activeKnowledgeBaseId.value) return
      topics.value = topics.value.filter(item => item.id !== topic.id)
      topicRemovedHandlers.forEach(handler => handler(topic.id))
      if (activeTopicId.value === topic.id) activeTopicId.value = ''
      showToast('专题已删除，资料已移回未分类。')
    } catch (error) {
      showToast(error instanceof Error ? error.message : '删除专题失败。')
    }
  }

  function selectTopic(topicId: string) {
    activeTopicId.value = topicId
    options.navigateToMaterials()
  }

  async function requestNewKnowledgeBase() {
    const name = (await promptText({
      title: '新建知识库',
      message: '知识库之间互相隔离：资料、笔记、专题、对话都不会串。',
      label: '知识库名称',
      placeholder: '例如：工作笔记',
      maxLength: 100,
      confirmText: '创建'
    }))?.trim()
    if (!name) return
    if (name.length > 100) {
      showToast('知识库名称不能超过 100 个字符。')
      return
    }

    try {
      const knowledgeBase = await createKnowledgeBaseApi(name)
      // 以服务端列表为准：只往本地数组里追加会让「首屏没读到列表」的会话永远只剩新建的这一个。
      try {
        knowledgeBases.value = await listKnowledgeBases()
      } catch {
        knowledgeBases.value = [...knowledgeBases.value, knowledgeBase]
      }
      await changeKnowledgeBase(knowledgeBase.id)
      showToast(`已创建并切换到“${knowledgeBase.name}”。`)
    } catch (error) {
      showToast(error instanceof Error ? error.message : '创建知识库失败。')
    }
  }

  /**
   * 删除当前知识库。
   *
   * 这是不可恢复操作，所以走 danger 确认框，并在文案里点明「MCP 客户端不会自动放宽范围」——
   * 用户很容易以为删掉库就等于回收了授权，实际只是那个客户端再也访问不到它。
   */
  async function requestDeleteKnowledgeBase() {
    const target = knowledgeBases.value.find(item => item.id === activeKnowledgeBaseId.value)
    if (!target) return
    if (target.isDefault) {
      showToast('默认知识库不能删除：未指定知识库的上传与检索都以它为兜底。')
      return
    }

    const confirmed = await confirmAction({
      title: `删除知识库“${target.name}”？`,
      message: '资料原文、切片与向量、笔记、专题、问答历史会一起删除，无法恢复。已连接到该知识库的 MCP 客户端不会自动放宽范围，但会再也访问不到它。',
      confirmText: '永久删除',
      tone: 'danger'
    })
    if (!confirmed) return

    try {
      const result = await deleteKnowledgeBaseApi(target.id)
      // 先把本地列表里的这一项摘掉：即使下面的列表刷新失败，界面也不该继续显示一个已删除的库。
      knowledgeBases.value = knowledgeBases.value.filter(item => item.id !== target.id)
      try {
        knowledgeBases.value = await listKnowledgeBases()
      } catch {
        // 刷新失败保留本地结果即可。
      }

      // 当前库被删掉后必须立刻切走，否则后续所有请求都会带着一个不存在的 ID。
      if (activeKnowledgeBaseId.value === target.id) {
        activeKnowledgeBaseId.value = ''
        const next = knowledgeBases.value[0]
        if (next) await changeKnowledgeBase(next.id)
      }

      showToast(`已删除“${result.name}”：资料 ${result.deletedDocuments} 篇、笔记 ${result.deletedNotes} 条、问答 ${result.deletedChatSessions} 段。`)
    } catch (error) {
      showToast(error instanceof Error ? error.message : '删除知识库失败。')
    }
  }

  return {
    knowledgeBases,
    activeKnowledgeBaseId,
    topics,
    activeTopicId,
    knowledgeBaseNameMap,
    onKnowledgeBaseChange,
    onTopicRemoved,
    loadKnowledgeBases,
    changeKnowledgeBase,
    onKnowledgeBaseImported,
    loadTopics,
    requestCreateTopic,
    renameTopic,
    removeTopic,
    selectTopic,
    requestNewKnowledgeBase,
    requestDeleteKnowledgeBase,
  }
}
