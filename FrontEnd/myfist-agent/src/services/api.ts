// 前端 API 统一出口。
//
// 实现按业务领域放在 `./api/` 下，本文件只做再导出，因此既有
// `import { xxx } from '../services/api'` 的写法完全不用改。
// 新增接口请加到对应领域文件；确实不属于任何领域时才回这里加。
//
// 目录约定：
//   api/http.ts       请求层（地址拼接、错误解析、超时、取消）——唯一允许出现 fetch 的地方
//   api/knowledge.ts  知识库、资料、专题、笔记、知识库包、检索、问答
//   api/companion.ts  伴侣（聊天记录导入、人格、会话）
//   api/agent.ts      Agent 工具/MCP 状态、MCP 客户端凭据
//   api/settings.ts   模型端点、Embedding 规格、Whisper、Agent 偏好默认值
//   api/study.ts      学习打卡与统计
//   api/backup.ts     桌面版备份与恢复
//   api/avatar.ts     分身（与知识库完全隔离）
//   api/jobs.ts       任务中心（长任务队列与实时流）
//   api/todos.ts      待办与到点提醒（全局）
//   api/entities.ts   概念实体（抽取、改名、别名、合并、屏蔽）
//   api/plugins.ts    插件安装、授权、配置、同步、版本
export * from './api/http'
export * from './api/auth'
export * from './api/knowledge'
export * from './api/companion'
export * from './api/agent'
export * from './api/settings'
export * from './api/study'
export * from './api/backup'
export * from './api/avatar'
export * from './api/jobs'
export * from './api/todos'
export * from './api/entities'
export * from './api/plugins'
