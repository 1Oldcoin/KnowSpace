// cytoscape-fcose 不自带类型声明，这里补一个最小声明。
//
// 只声明我们在 GraphView.vue 里真正用到的形状：把它当作 cytoscape 的布局/扩展注册对象。
// 不追求覆盖 fcose 全部选项——那会把一份第三方 JS 配置表抄进来，改一次就要跟着改。
declare module 'cytoscape-fcose' {
  import type cytoscape from 'cytoscape'

  /** cytoscape 的扩展对象（注册用），同时可以当作 layout 实现。 */
  const extension: cytoscape.Ext

  export default extension
}
