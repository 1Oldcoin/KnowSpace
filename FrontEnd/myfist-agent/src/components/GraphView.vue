<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, ref, shallowRef, watch } from 'vue'
import cytoscape from 'cytoscape'
import fcose from 'cytoscape-fcose'
import { Ban, FileText, Info, Layers, LoaderCircle, Maximize2, Network, NotebookPen, RefreshCw, Sparkles, Tag, Wand2, ZoomIn, ZoomOut } from 'lucide-vue-next'
import type { KnowledgeEntity, KnowledgeGraph, KnowledgeGraphEdge, KnowledgeGraphNode } from '../services/api'
import {
  getKnowledgeGraph,
  listEntities,
  mergeEntity,
  queueEntityExtraction,
  renameEntity,
  setEntityBlocked,
} from '../services/api'
import { confirmAction, promptText } from '../services/dialog'

// fcose 是力导向布局的扩展，必须先注册才能作为 `layout: { name: 'fcose' }` 使用。
// 注册放在模块顶层而不是 onMounted：同一页面反复进出时会重复注册，cytoscape 会告警。
cytoscape.use(fcose)

const props = defineProps<{
  activeKnowledgeBaseId: string
  isApiOnline: boolean
}>()
const emit = defineEmits<{ notice: [message: string] }>()

/** 画布容器。cytoscape 需要真实的 DOM 元素，所以用模板 ref 而不是 v-html。 */
const canvasRef = ref<HTMLDivElement | null>(null)
/** cytoscape 实例。用 shallowRef：它的内部结构很深，做深度响应式既没必要也很卡。 */
const cy = shallowRef<cytoscape.Core | null>(null)

const graph = ref<KnowledgeGraph | null>(null)
const loading = ref(false)
const errorMessage = ref('')
/** 当前选中的节点；右侧详情面板用。 */
const selected = ref<KnowledgeGraphNode | null>(null)
/** 与选中节点直接相连的节点 ID 集合，用于高亮。 */
const highlighted = ref<Set<string>>(new Set())

/** 相似边阈值。前端只暴露一个就够了，节点上限与邻居数用后端默认值。 */
const threshold = ref(0.72)
/** 是否只看自己建的边（隐藏「算法猜的」相似边）。默认显示，但用户可以一键关掉。 */
const showSimilar = ref(true)
/**
 * 是否显示概念实体。默认关：「我有哪些资料」是主线，概念节点默认挤进来会盖住它。
 * 想看清楚资料在讲什么的时候再打开。
 */
const showEntities = ref(false)

let requestId = 0

const kindLabels: Record<string, string> = { document: '资料', note: '笔记', topic: '专题', entity: '概念' }
const kindIcons = { document: FileText, note: NotebookPen, topic: Layers, entity: Tag }

/**
 * 把接口数据转成 cytoscape 的 elements。
 *
 * 过滤掉两端不存在的边：后端已经保证不产生悬空边，但前端再做一次是廉价的保险——
 * 一条悬空边会让 cytoscape 静默丢弃整批 elements，排查起来非常费劲。
 *
 * 「显示概念」关掉时，实体节点连同挂在它们身上的提及/共现边一起不画：
 * 概念节点数量多，混在资料里会盖住"我到底有哪些资料"这个主线。
 */
function buildElements(data: KnowledgeGraph, includeSimilar: boolean, includeEntities: boolean): cytoscape.ElementDefinition[] {
  const visibleNodes = includeEntities ? data.nodes : data.nodes.filter(node => node.kind !== 'entity')
  const known = new Set(visibleNodes.map(node => node.id))
  const elements: cytoscape.ElementDefinition[] = []

  for (const node of visibleNodes) {
    elements.push({
      data: {
        id: node.id,
        label: node.label,
        kind: node.kind,
        subtitle: node.subtitle ?? '',
        // 节点大小：weight 是 0~1，映射到 26~58 px。用 sqrt 让差异更明显一点。
        size: Math.round(26 + 32 * Math.sqrt(Math.max(0, Math.min(1, node.weight)))),
      },
    })
  }

  for (const edge of data.edges) {
    if (!includeSimilar && edge.kind === 'similar') continue
    if (!known.has(edge.source) || !known.has(edge.target)) continue
    elements.push({
      data: {
        id: `${edge.kind}:${edge.source}:${edge.target}`,
        source: edge.source,
        target: edge.target,
        kind: edge.kind,
        weight: edge.weight,
      },
    })
  }

  return elements
}

/** 图与配色。刻意让「算出来的相似边」与「用户建的关系」在视觉上完全不同。 */
const graphStyle: cytoscape.StylesheetStyle[] = [
  {
    selector: 'node',
    style: {
      'background-color': '#ffffff',
      'border-width': 1.5,
      'border-color': '#cfd9d1',
      label: 'data(label)',
      color: '#4c594f',
      'font-size': 9,
      'text-valign': 'bottom',
      'text-margin-y': 5,
      'text-max-width': '96px',
      'text-wrap': 'ellipsis',
      width: 'data(size)',
      height: 'data(size)',
      'transition-property': 'opacity, border-width, background-color',
      'transition-duration': 120,
    },
  },
  {
    selector: 'node[kind = "topic"]',
    style: {
      shape: 'round-rectangle',
      'background-color': '#f3effa',
      'border-color': '#b9a8dd',
      color: '#6b5b91',
      'font-weight': 600,
    },
  },
  {
    selector: 'node[kind = "document"]',
    style: {
      shape: 'ellipse',
      'background-color': '#eaf4ec',
      'border-color': '#9ec7ab',
      color: '#4f6f5a',
    },
  },
  {
    selector: 'node[kind = "note"]',
    style: {
      shape: 'round-rectangle',
      'background-color': '#fdf3e8',
      'border-color': '#e0bb95',
      color: '#8a6a4d',
    },
  },
  {
    // 概念实体画成菱形：形状本身就在说"这是模型抽出来的，不是我建的"。
    selector: 'node[kind = "entity"]',
    style: {
      shape: 'diamond',
      'background-color': '#eef4fb',
      'border-color': '#a9c2de',
      'border-style': 'dashed',
      color: '#4f6784',
      'font-size': 8,
    },
  },
  { selector: 'node:selected', style: { 'border-width': 3, 'border-color': '#397c65' } },
  { selector: 'edge', style: { width: 1, 'line-color': '#e0e6e1', 'curve-style': 'bezier', opacity: 0.85 } },
  {
    selector: 'edge[kind = "topic"]',
    style: { 'line-color': '#dcd4ee', 'line-style': 'dashed', width: 1 },
  },
  {
    selector: 'edge[kind = "citation"]',
    style: { 'line-color': '#7fb894', width: 1.6, opacity: 0.9 },
  },
  {
    selector: 'edge[kind = "similar"]',
    style: {
      'line-color': '#b6cfe0',
      'line-style': 'dotted',
      width: 1.2,
      opacity: 0.75,
    },
  },
  {
    // 提及边：概念 → 资料。极淡，只用来回答"这个概念我是从哪份资料里看来的"。
    selector: 'edge[kind = "mention"]',
    style: { 'line-color': '#d5e2f0', 'line-style': 'dashed', width: 0.9, opacity: 0.6 },
  },
  {
    // 共现边：两个概念常一起出现。用点线，避免被当成"知识关联"。
    selector: 'edge[kind = "cooccur"]',
    style: { 'line-color': '#c9d6e6', 'line-style': 'dotted', width: 1.1, opacity: 0.7 },
  },
  { selector: '.dimmed', style: { opacity: 0.18 } },
]

function render() {
  const container = canvasRef.value
  if (!container) return

  const data = graph.value
  if (!data) {
    cy.value?.destroy()
    cy.value = null
    return
  }

  cy.value?.destroy()
  const instance = cytoscape({
    container,
    elements: buildElements(data, showSimilar.value, showEntities.value),
    style: graphStyle,
    minZoom: 0.2,
    maxZoom: 3,
    // 布局交给 fcose：力导向里对「簇」的表现最好，且支持 incremental。
    layout: {
      name: 'fcose',
      animate: false,
      quality: 'default',
      randomize: true,
      nodeSeparation: 90,
      idealEdgeLength: 90,
      nodeRepulsion: 6000,
      padding: 28,
    } as cytoscape.LayoutOptions,
  })

  instance.on('tap', 'node', (event) => {
    const id = event.target.id() as string
    selected.value = data.nodes.find(node => node.id === id) ?? null
    const neighbours = new Set<string>([id])
    for (const edge of data.edges) {
      if (edge.source === id) neighbours.add(edge.target)
      if (edge.target === id) neighbours.add(edge.source)
    }

    highlighted.value = neighbours
    instance.elements().addClass('dimmed')
    void neighbourSelector(neighbours, instance)
  })

  instance.on('tap', (event) => {
    if (event.target === instance) clearSelection()
  })

  cy.value = instance
}

/** 只高亮选中节点与其一跳邻居，其余淡出。 */
function neighbourSelector(neighbours: Set<string>, instance: cytoscape.Core) {
  instance.elements().addClass('dimmed')
  for (const id of neighbours) {
    const element = instance.getElementById(id)
    if (element.nonempty()) element.removeClass('dimmed')
  }

  // 用集合的 filter 而不是按下标遍历：cytoscape 的集合在类型上是可能越界的，
  // 而且 filter 的语义（"保留两端都可见的边"）比手写下标更直白。
  instance
    .edges()
    .filter(edge => neighbours.has(edge.source().id()) || neighbours.has(edge.target().id()))
    .removeClass('dimmed')
}

function clearSelection() {
  selected.value = null
  highlighted.value = new Set()
  cy.value?.elements().removeClass('dimmed')
}

async function load(notice = false) {
  const knowledgeBaseId = props.activeKnowledgeBaseId
  if (!knowledgeBaseId) {
    graph.value = null
    errorMessage.value = ''
    return
  }

  const current = ++requestId
  loading.value = true
  errorMessage.value = ''
  clearSelection()
  try {
    const result = await getKnowledgeGraph(knowledgeBaseId, { threshold: threshold.value })
    // 切知识库后迟到的旧响应必须丢弃，否则会画出上一个库的图。
    if (current !== requestId) return
    graph.value = result
    // 必须等 DOM 更新：画布容器在 `v-if="graph"` 里，此刻还没挂到文档上，
    // 直接 render() 会拿到 null 的 ref 并静默返回（不报错，但永远画不出图）。
    await nextTick()
    if (current !== requestId) return
    render()
    if (notice) emit('notice', `图谱已更新：${result.nodes.length} 个节点、${result.edges.length} 条连线`)
  } catch (error) {
    if (current !== requestId) return
    graph.value = null
    errorMessage.value = error instanceof Error ? error.message : '加载图谱失败'
    cy.value?.destroy()
    cy.value = null
  } finally {
    if (current === requestId) loading.value = false
  }
}

/** 只切换相似边显示与隐藏：不值得为此再请求一次接口，重画即可。 */
async function rerender() {
  // 勾选/取消勾选可能刚好发生在「容器还没挂载」的瞬间，同样等一拍更稳。
  await nextTick()
  render()
  clearSelection()
}

const nodeCounts = computed(() => {
  const counts = { document: 0, note: 0, topic: 0, entity: 0 }
  for (const node of graph.value?.nodes ?? []) {
    if (node.kind in counts) counts[node.kind as keyof typeof counts] += 1
  }

  return counts
})

const edgeCounts = computed(() => {
  const counts = { topic: 0, citation: 0, similar: 0, mention: 0, cooccur: 0 }
  for (const edge of graph.value?.edges ?? []) {
    if (edge.kind in counts) counts[edge.kind as keyof typeof counts] += 1
  }

  return counts
})

const isEmpty = computed(() => !!graph.value && graph.value.nodes.length === 0)

/** 选中节点的邻居计数，详情面板里用。 */
const selectedDegree = computed(() => {
  const node = selected.value
  const data = graph.value
  if (!node || !data) return 0
  return data.edges.filter(edge => edge.source === node.id || edge.target === node.id).length
})

/** 选中节点的邻居列表（最多 8 个），点一下可以跳过去。 */
const selectedNeighbours = computed<KnowledgeGraphNode[]>(() => {
  const node = selected.value
  const data = graph.value
  if (!node || !data) return []
  const ids = new Set<string>()
  for (const edge of data.edges) {
    if (edge.source === node.id) ids.add(edge.target)
    if (edge.target === node.id) ids.add(edge.source)
  }
  return data.nodes.filter(item => ids.has(item.id)).slice(0, 8)
})

function focusOn(nodeId: string) {
  const instance = cy.value
  if (!instance) return
  const element = instance.getElementById(nodeId)
  if (element.nonempty()) {
    instance.animate({ center: { eles: element }, zoom: 1.2 }, { duration: 260 })
    element.select()
    selected.value = graph.value?.nodes.find(node => node.id === nodeId) ?? null
  }
}

function zoomBy(factor: number) {
  const instance = cy.value
  if (!instance) return
  instance.zoom({ level: instance.zoom() * factor, renderedPosition: { x: instance.width() / 2, y: instance.height() / 2 } })
}

/** 重排：布局跑一次，用于节点被拖动后恢复结构。 */
function relayout() {
  cy.value?.layout({ name: 'fcose', animate: 'end', randomize: false, padding: 28 } as cytoscape.LayoutOptions).run()
}

function edgeLabel(kind: KnowledgeGraphEdge['kind']) {
  return kind === 'citation'
    ? '引用'
    : kind === 'similar'
      ? '相似'
      : kind === 'mention'
        ? '提及'
        : kind === 'cooccur'
          ? '共现'
          : '专题'
}

// ---------- 概念实体（N5）：抽取与人工纠错 ----------

/** 当前知识库的实体列表；只用于纠错面板，图上的实体来自 graph 接口。 */
const entities = ref<KnowledgeEntity[]>([])
const entitiesLoading = ref(false)
const extracting = ref(false)
/** 正在等待后端返回的实体 ID；用来禁用那一行的按钮，避免连点重复提交。 */
const busyEntityId = ref<string | null>(null)
/** 正在为哪个实体选择合并目标；null 表示没有展开。 */
const mergingId = ref<string | null>(null)
const mergeTargetId = ref('')
/** 是否显示纠错面板。默认收起：它是「维护工具」，不是每天要看的东西。 */
const showEntityPanel = ref(false)

/** 可合并的其他实体（排除自己，也排除已被合并/屏蔽的）。 */
const mergeCandidates = computed(() =>
  entities.value.filter(entity => entity.id !== mergingId.value && entity.status === 'active'),
)

async function loadEntities() {
  const knowledgeBaseId = props.activeKnowledgeBaseId
  if (!knowledgeBaseId) {
    entities.value = []
    return
  }

  entitiesLoading.value = true
  try {
    entities.value = await listEntities(knowledgeBaseId)
  } catch {
    // 实体列表失败不该拖垮图谱本身：图已经画出来了，这里静默降级为空列表。
    entities.value = []
  } finally {
    entitiesLoading.value = false
  }
}

/** 排抽取任务。返回的是"排了几个"，抽取本身在任务中心里慢慢跑。 */
async function runExtraction() {
  const knowledgeBaseId = props.activeKnowledgeBaseId
  if (!knowledgeBaseId || extracting.value) return

  extracting.value = true
  try {
    const result = await queueEntityExtraction(knowledgeBaseId)
    if (result.queued === 0) {
      emit('notice', '没有需要抽取的资料：都已经抽过，且内容没有变化。')
    } else {
      emit('notice', `已排 ${result.queued} 份资料的抽取任务，完成后点「重新计算」就能看到概念。`)
    }

    // 抽取是异步的，但这里刷新一次列表：万一任务跑得比人点得快，用户能立刻看到结果。
    await loadEntities()
  } catch (error) {
    emit('notice', error instanceof Error ? error.message : '排抽取任务失败')
  } finally {
    extracting.value = false
  }
}

/** 改名。旧名字会自动降级成别名，所以放心改。 */
async function renameEntityRow(entity: KnowledgeEntity) {
  const name = await promptText({
    title: '修改概念名称',
    message: '旧名字会保留为别名，下次抽取时同样的写法仍然归到这个概念。',
    label: '名称',
    value: entity.name,
    maxLength: 40,
  })

  if (name === null) return
  const trimmed = name.trim()
  if (!trimmed || trimmed === entity.name) return

  busyEntityId.value = entity.id
  try {
    await renameEntity(entity.id, trimmed)
    emit('notice', `已改名为「${trimmed}」`)
    await refreshAfterCorrection()
  } catch (error) {
    emit('notice', error instanceof Error ? error.message : '改名失败')
  } finally {
    busyEntityId.value = null
  }
}

/** 展开/收起合并目标选择。 */
function startMerge(entity: KnowledgeEntity) {
  mergingId.value = mergingId.value === entity.id ? null : entity.id
  mergeTargetId.value = ''
}

/** 把选中的实体合并进当前这一行（当前行保留，选中的消失）。 */
async function confirmMerge(entity: KnowledgeEntity) {
  const target = mergeCandidates.value.find(item => item.id === mergeTargetId.value)
  if (!target) return

  const accepted = await confirmAction({
    title: '合并概念',
    message: `「${target.name}」会被合并进「${entity.name}」，前者的资料与提及都会归到后者。合并后仍然可以从别名里找回原来的写法。`,
    confirmText: '合并',
  })

  if (!accepted) return

  busyEntityId.value = entity.id
  try {
    await mergeEntity(entity.id, target.id)
    emit('notice', `已把「${target.name}」合并进「${entity.name}」`)
    mergingId.value = null
    mergeTargetId.value = ''
    await refreshAfterCorrection()
  } catch (error) {
    emit('notice', error instanceof Error ? error.message : '合并失败')
  } finally {
    busyEntityId.value = null
  }
}

/** 屏蔽（= 删除）。保留名字占位，所以下次抽取不会把它抽回来。 */
async function toggleEntityBlocked(entity: KnowledgeEntity) {
  const blocking = entity.status !== 'blocked'
  if (blocking) {
    const accepted = await confirmAction({
      title: '屏蔽这个概念',
      message: `「${entity.name}」将不再出现在图谱与抽取结果里。之后重新抽取也不会把它加回来（名字仍占位）。`,
      confirmText: '屏蔽',
      tone: 'danger',
    })

    if (!accepted) return
  }

  busyEntityId.value = entity.id
  try {
    await setEntityBlocked(entity.id, blocking)
    emit('notice', blocking ? `已屏蔽「${entity.name}」` : `已还原「${entity.name}」`)
    await refreshAfterCorrection()
  } catch (error) {
    emit('notice', error instanceof Error ? error.message : '操作失败')
  } finally {
    busyEntityId.value = null
  }
}

/** 纠错后同时刷新列表与图谱：只刷新一个会让两处对不上。 */
async function refreshAfterCorrection() {
  await loadEntities()
  await load()
}

watch(() => props.activeKnowledgeBaseId, () => {
  void load()
  void loadEntities()
})

watch(showEntities, () => { void rerender() })

onMounted(() => {
  void load()
  void loadEntities()
})

// 必须在卸载时销毁：cytoscape 会挂 window 级监听，不销毁就会在切页后继续占内存。
onBeforeUnmount(() => {
  cy.value?.destroy()
  cy.value = null
})
</script>

<template>
  <section class="page-heading-row">
    <div>
      <div class="eyebrow"><span class="eyebrow-line"></span> KNOWLEDGE GRAPH</div>
      <h1>知识图谱</h1>
      <p class="welcome-copy">看见资料之间的关系：谁被引用、谁在讲同一件事、哪些笔记还是孤岛。</p>
    </div>
    <div class="graph-actions">
      <button class="button button-soft" :disabled="extracting || !activeKnowledgeBaseId" @click="runExtraction">
        <LoaderCircle v-if="extracting" class="graph-spin" :size="15" />
        <Wand2 v-else :size="15" />
        抽取概念
      </button>
      <button class="button button-soft" :disabled="loading || !activeKnowledgeBaseId" @click="load(true)">
        <LoaderCircle v-if="loading" class="graph-spin" :size="15" />
        <RefreshCw v-else :size="15" />
        重新计算
      </button>
    </div>
  </section>

  <p v-if="!isApiOnline" class="graph-banner">本地知识库服务未连接，图谱暂时不可用。</p>
  <p v-else-if="!activeKnowledgeBaseId" class="graph-banner">先在左上角选择一个知识库。</p>
  <p v-else-if="errorMessage" class="graph-banner graph-banner-error">{{ errorMessage }}</p>

  <article v-if="graph" class="graph-shell">
    <div class="graph-toolbar">
      <div class="graph-legend">
        <span class="graph-legend-item"><i class="legend-dot legend-topic"></i>专题 {{ nodeCounts.topic }}</span>
        <span class="graph-legend-item"><i class="legend-dot legend-document"></i>资料 {{ nodeCounts.document }}</span>
        <span class="graph-legend-item"><i class="legend-dot legend-note"></i>笔记 {{ nodeCounts.note }}</span>
        <span v-if="nodeCounts.entity" class="graph-legend-item"><i class="legend-dot legend-entity"></i>概念 {{ nodeCounts.entity }}</span>
        <span class="graph-legend-sep"></span>
        <span class="graph-legend-item"><i class="legend-line legend-citation"></i>引用 {{ edgeCounts.citation }}</span>
        <span class="graph-legend-item"><i class="legend-line legend-similar"></i>相似 {{ edgeCounts.similar }}</span>
        <span class="graph-legend-item"><i class="legend-line legend-membership"></i>专题归属 {{ edgeCounts.topic }}</span>
        <span v-if="edgeCounts.cooccur" class="graph-legend-item"><i class="legend-line legend-cooccur"></i>共现 {{ edgeCounts.cooccur }}</span>
      </div>
      <div class="graph-tools">
        <label class="graph-toggle" title="相似边由资料内容向量计算得到，不是用户建立的关系">
          <input v-model="showSimilar" type="checkbox" @change="rerender">
          显示相似边
        </label>
        <label class="graph-toggle" title="概念由模型从资料切片里抽取，可能抽错；可在下面「概念纠错」里改名、合并或屏蔽">
          <input v-model="showEntities" type="checkbox">
          显示概念
        </label>
        <button class="graph-tool-button" aria-label="放大" title="放大" @click="zoomBy(1.2)"><ZoomIn :size="15" /></button>
        <button class="graph-tool-button" aria-label="缩小" title="缩小" @click="zoomBy(0.8)"><ZoomOut :size="15" /></button>
        <button class="graph-tool-button" aria-label="重新布局" title="重新布局" @click="relayout"><Maximize2 :size="15" /></button>
      </div>
    </div>

    <div class="graph-stage">
      <div ref="canvasRef" class="graph-canvas" :class="{ 'graph-canvas-loading': loading }"></div>

      <p v-if="loading && !graph.nodes.length" class="graph-overlay">
        <LoaderCircle class="graph-spin" :size="16" /> 正在计算图谱…
      </p>
      <p v-else-if="isEmpty" class="graph-overlay">
        <Network :size="16" /> 这个知识库还没有资料和笔记。
      </p>

      <aside v-if="selected" class="graph-detail">
        <div class="graph-detail-head">
          <span class="graph-detail-kind" :class="`kind-${selected.kind}`">{{ kindLabels[selected.kind] }}</span>
          <button class="graph-detail-close" aria-label="关闭详情" @click="clearSelection">✕</button>
        </div>
        <h3>{{ selected.label }}</h3>
        <p v-if="selected.subtitle" class="graph-detail-subtitle">{{ selected.subtitle }}</p>
        <p class="graph-detail-meta">{{ selectedDegree }} 条连线</p>
        <div v-if="selectedNeighbours.length" class="graph-detail-links">
          <span>相邻</span>
          <button v-for="neighbour in selectedNeighbours" :key="neighbour.id" class="graph-detail-chip" @click="focusOn(neighbour.id)">
            <component :is="kindIcons[neighbour.kind]" :size="11" />
            {{ neighbour.label }}
          </button>
        </div>
      </aside>
    </div>
  </article>

  <section v-if="graph" class="graph-footnote-row">
    <div class="graph-threshold">
      <label for="graph-threshold">相似阈值 <strong>{{ threshold.toFixed(2) }}</strong></label>
      <input id="graph-threshold" v-model.number="threshold" type="range" min="0.5" max="0.95" step="0.01" @change="load()">
      <span class="graph-threshold-hint">调低会连出更多、也更弱的相似关系</span>
    </div>
    <ul v-if="graph.hints.length" class="graph-hints">
      <li v-for="hint in graph.hints" :key="hint"><Info :size="12" /> {{ hint }}</li>
    </ul>
  </section>

  <section v-if="graph" class="graph-entity-panel">
    <button class="graph-entity-panel-head" @click="showEntityPanel = !showEntityPanel">
      <span class="graph-entity-panel-title">
        <Tag :size="13" />
        概念纠错
        <span class="graph-entity-panel-count">{{ entities.length }} 个概念</span>
      </span>
      <span class="graph-entity-panel-toggle">{{ showEntityPanel ? '收起' : '展开' }}</span>
    </button>

    <div v-if="showEntityPanel" class="graph-entity-panel-body">
      <p class="graph-entity-panel-note">
        概念由模型从资料切片里抽取，可能抽错：把两个说法一致的合并、把噪音屏蔽、把写错的改名。
        屏蔽等于删除，但名字仍占位，所以下次抽取不会把它加回来。
      </p>

      <p v-if="entitiesLoading" class="graph-entity-empty">正在读取概念…</p>
      <p v-else-if="!entities.length" class="graph-entity-empty">
        这个知识库还没有概念。点右上角「抽取概念」，会为每份已入库的资料排一个抽取任务。
      </p>

      <ul v-else class="graph-entity-list">
        <li v-for="entity in entities" :key="entity.id" class="graph-entity-row">
          <div class="graph-entity-main">
            <span class="graph-entity-name">{{ entity.name }}</span>
            <span class="graph-entity-meta">{{ entity.kind }} · 出现在 {{ entity.documentCount }} 份资料 · 提及 {{ entity.mentionCount }}</span>
            <span v-if="entity.aliases.length" class="graph-entity-alias">别名：{{ entity.aliases.join('、') }}</span>
          </div>
          <div class="graph-entity-actions">
            <button class="graph-entity-action" :disabled="busyEntityId === entity.id" @click="renameEntityRow(entity)">改名</button>
            <button class="graph-entity-action" :disabled="busyEntityId === entity.id || mergeCandidates.length === 0" @click="startMerge(entity)">合并</button>
            <button class="graph-entity-action graph-entity-action-danger" :disabled="busyEntityId === entity.id" @click="toggleEntityBlocked(entity)">
              <Ban :size="10" /> 屏蔽
            </button>
          </div>

          <div v-if="mergingId === entity.id" class="graph-entity-merge-row">
            <label :for="`merge-${entity.id}`">合并进</label>
            <select :id="`merge-${entity.id}`" v-model="mergeTargetId">
              <option value="">选择一个概念</option>
              <option v-for="candidate in mergeCandidates" :key="candidate.id" :value="candidate.id">{{ candidate.name }}</option>
            </select>
            <button class="graph-entity-action" :disabled="!mergeTargetId || busyEntityId === entity.id" @click="confirmMerge(entity)">确定</button>
            <button class="graph-entity-action" @click="startMerge(entity)">取消</button>
          </div>
        </li>
      </ul>
    </div>
  </section>

  <article v-if="graph" class="graph-explainer">
    <Sparkles :size="16" />
    <p>
      引用与专题归属是你自己建立的关系；相似连线由资料内容向量算出，可能猜错；
      概念节点由模型从资料里抽取，共现连线只说明两个概念常出现在同一批资料里，<strong>不代表因果关系</strong>。
      图谱只用于看清结构，<strong>不参与问答检索</strong>，也不会改变任何资料的处理结果。
    </p>
  </article>
</template>

<style scoped>
.graph-actions { display: flex; gap: 8px; }
.graph-banner { margin: 16px 0 0; padding: 14px 16px; border: 1px dashed #e4eae4; border-radius: 10px; color: #a2aca5; background: #fcfdfc; font-size: 9px; }
.graph-banner-error { border-style: solid; border-color: #f0dcd8; color: #b0766d; background: #fdf8f7; }
.graph-shell { margin-top: 18px; border: 1px solid #e9ede8; border-radius: 12px; background: #fff; overflow: hidden; }
.graph-toolbar { display: flex; align-items: center; justify-content: space-between; gap: 12px; padding: 10px 14px; border-bottom: 1px solid #f0f2ef; flex-wrap: wrap; }
.graph-legend { display: flex; align-items: center; gap: 12px; flex-wrap: wrap; color: #8b968e; font-size: 8px; }
.graph-legend-item { display: inline-flex; align-items: center; gap: 5px; }
.graph-legend-sep { width: 1px; height: 12px; background: #eaece9; }
.legend-dot { width: 8px; height: 8px; border-radius: 50%; border: 1.5px solid; }
.legend-topic { background: #f3effa; border-color: #b9a8dd; }
.legend-document { background: #eaf4ec; border-color: #9ec7ab; }
.legend-note { background: #fdf3e8; border-color: #e0bb95; }
.legend-entity { background: #eef4fb; border-color: #a9c2de; border-radius: 2px; transform: rotate(45deg); }
.legend-line { width: 14px; height: 0; border-top-width: 1.6px; border-top-style: solid; }
.legend-citation { border-top-color: #7fb894; }
.legend-similar { border-top-color: #b6cfe0; border-top-style: dotted; }
.legend-membership { border-top-color: #dcd4ee; border-top-style: dashed; }
.legend-cooccur { border-top-color: #c9d6e6; border-top-style: dotted; }
.graph-tools { display: flex; align-items: center; gap: 6px; }
.graph-toggle { display: inline-flex; align-items: center; gap: 5px; color: #8b968e; font-size: 8px; cursor: pointer; }
.graph-tool-button { width: 26px; height: 26px; display: grid; place-items: center; border: 1px solid #e6ebe6; border-radius: 7px; color: #7c8880; background: #fff; }
.graph-tool-button:hover { border-color: #cbdccf; background: #f9fcf9; }
.graph-stage { position: relative; height: min(62vh, 560px); background: linear-gradient(180deg, #fdfefd, #fafcfa); }
.graph-canvas { width: 100%; height: 100%; }
.graph-canvas-loading { opacity: .55; }
.graph-overlay { position: absolute; inset: 0; display: flex; align-items: center; justify-content: center; gap: 6px; color: #a2aca5; font-size: 9px; pointer-events: none; }
.graph-detail { position: absolute; top: 12px; right: 12px; width: 208px; padding: 11px 12px; border: 1px solid #e6ebe6; border-radius: 10px; background: #ffffffef; box-shadow: 0 6px 20px #2c44331a; backdrop-filter: blur(4px); }
.graph-detail-head { display: flex; align-items: center; justify-content: space-between; }
.graph-detail-kind { padding: 2px 6px; border-radius: 5px; font-size: 8px; }
.graph-detail-kind.kind-topic { color: #6b5b91; background: #f3effa; }
.graph-detail-kind.kind-document { color: #4f6f5a; background: #eaf4ec; }
.graph-detail-kind.kind-note { color: #8a6a4d; background: #fdf3e8; }
.graph-detail-kind.kind-entity { color: #4f6784; background: #eef4fb; }
.graph-detail-close { border: 0; color: #a9b3ac; background: transparent; font-size: 10px; }
.graph-detail h3 { margin: 8px 0 0; color: #3f4c44; font-size: 10px; font-weight: 600; line-height: 1.5; word-break: break-word; }
.graph-detail-subtitle { margin: 5px 0 0; color: #8b968e; font-size: 8px; line-height: 1.6; display: -webkit-box; overflow: hidden; -webkit-box-orient: vertical; -webkit-line-clamp: 3; }
.graph-detail-meta { margin: 6px 0 0; color: #a5aea7; font-size: 8px; }
.graph-detail-links { display: flex; align-items: center; flex-wrap: wrap; gap: 4px; margin-top: 8px; padding-top: 8px; border-top: 1px solid #f0f2ef; }
.graph-detail-links > span { color: #b0b8b2; font-size: 8px; }
.graph-detail-chip { display: inline-flex; align-items: center; gap: 3px; max-width: 100%; padding: 2px 6px; overflow: hidden; border: 1px solid #e6ebe6; border-radius: 5px; color: #77857c; background: #fff; font-size: 8px; text-overflow: ellipsis; white-space: nowrap; }
.graph-detail-chip:hover { border-color: #cbdccf; background: #f9fcf9; }
.graph-footnote-row { display: flex; align-items: flex-start; justify-content: space-between; gap: 18px; margin-top: 14px; flex-wrap: wrap; }
.graph-threshold { display: flex; align-items: center; gap: 8px; color: #8b968e; font-size: 8px; }
.graph-threshold strong { color: #5d8669; }
.graph-threshold input { width: 120px; accent-color: #6aa87f; }
.graph-threshold-hint { color: #b0b8b2; }
.graph-hints { margin: 0; padding: 0; list-style: none; display: flex; flex-direction: column; gap: 5px; }
.graph-hints li { display: flex; align-items: flex-start; gap: 5px; color: #a9a08f; font-size: 8px; line-height: 1.6; }
.graph-explainer { display: flex; gap: 9px; margin-top: 16px; padding: 13px 15px; border: 1px solid #eef1ee; border-radius: 10px; color: #8b968e; background: #fbfcfb; }
.graph-explainer svg { flex: 0 0 auto; margin-top: 1px; color: #9bb7a3; }
.graph-explainer p { margin: 0; font-size: 8px; line-height: 1.8; }
.graph-explainer strong { color: #5d8669; }
.graph-entity-panel { margin-top: 16px; border: 1px solid #eef1ee; border-radius: 10px; background: #fff; overflow: hidden; }
.graph-entity-panel-head { display: flex; align-items: center; justify-content: space-between; width: 100%; padding: 11px 14px; border: 0; background: transparent; cursor: pointer; }
.graph-entity-panel-head:hover { background: #fbfcfb; }
.graph-entity-panel-title { display: inline-flex; align-items: center; gap: 6px; color: #5d6a61; font-size: 9px; font-weight: 600; }
.graph-entity-panel-count { color: #a9b3ac; font-weight: 400; }
.graph-entity-panel-toggle { color: #a9b3ac; font-size: 8px; }
.graph-entity-panel-body { padding: 0 14px 14px; border-top: 1px solid #f2f4f1; }
.graph-entity-panel-note { margin: 10px 0 12px; color: #a9a08f; font-size: 8px; line-height: 1.8; }
.graph-entity-empty { margin: 12px 0; color: #a9b3ac; font-size: 8px; line-height: 1.8; }
.graph-entity-list { margin: 10px 0 0; padding: 0; list-style: none; display: flex; flex-direction: column; gap: 6px; max-height: 300px; overflow-y: auto; }
.graph-entity-row { display: flex; align-items: center; justify-content: space-between; gap: 10px; flex-wrap: wrap; padding: 8px 10px; border: 1px solid #f2f4f1; border-radius: 8px; background: #fdfefd; }
.graph-entity-main { display: flex; flex-direction: column; gap: 2px; min-width: 0; }
.graph-entity-name { color: #3f4c44; font-size: 9px; font-weight: 600; word-break: break-word; }
.graph-entity-meta { color: #a9b3ac; font-size: 8px; }
.graph-entity-alias { color: #b5aca0; font-size: 8px; }
.graph-entity-actions { display: flex; align-items: center; gap: 5px; flex: 0 0 auto; }
.graph-entity-action { display: inline-flex; align-items: center; gap: 3px; padding: 3px 8px; border: 1px solid #e6ebe6; border-radius: 6px; color: #77857c; background: #fff; font-size: 8px; cursor: pointer; }
.graph-entity-action:hover:not(:disabled) { border-color: #cbdccf; background: #f9fcf9; }
.graph-entity-action:disabled { color: #c6cdc8; cursor: not-allowed; }
.graph-entity-action-danger:hover:not(:disabled) { border-color: #edd6d1; color: #b0766d; background: #fdf8f7; }
.graph-entity-merge-row { display: flex; align-items: center; gap: 6px; width: 100%; padding-top: 8px; border-top: 1px dashed #f0f2ef; color: #8b968e; font-size: 8px; }
.graph-entity-merge-row select { max-width: 180px; padding: 3px 6px; border: 1px solid #e6ebe6; border-radius: 6px; color: #5d6a61; background: #fff; font-size: 8px; }
.graph-spin { animation: graph-rotate 1.4s linear infinite; }
@keyframes graph-rotate { to { transform: rotate(360deg); } }

@media (max-width: 700px) {
  .graph-stage { height: 52vh; }
  .graph-detail { width: 176px; }
  .graph-legend-sep { display: none; }
  .graph-entity-merge-row select { max-width: 100%; }
}
</style>
