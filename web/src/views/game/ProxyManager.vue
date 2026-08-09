<template>
  <div class="proxy-manager">
    <h1>代理管理</h1>
    <p>用于管理已启动的代理服务器</p>

    <div class="proxy-header">
      <button class="toggle-log-btn" @click="showLogs = !showLogs" :disabled="!logs.length">
        {{ showLogs ? '隐藏日志' : '查看日志' }}
      </button>
      <button class="close-all-btn" @click="showCloseAllConfirm" :disabled="!proxyList.length">
        关闭全部代理
      </button>
    </div>

    <div class="proxy-stats" v-if="proxyList.length">
      <p>当前运行的代理数量: <strong>{{ proxyList.length }}</strong></p>
    </div>

    <p v-if="launchMsg" class="launch-msg" :class="{ 'launch-msg-err': launchErr }">
      <font-awesome-icon v-if="!launchErr" :icon="['fas','circle-check']" class="msg-ico" />
      {{ launchMsg }}
    </p>

    <!-- 注入 / 启动影子端 实时日志面板 -->
    <div v-if="showLogs && logs.length" class="inject-logs">
      <div class="inject-logs-head">
        <span>运行日志（注入过程）</span>
        <button class="log-clear-btn" @click="logs = []">清空显示</button>
      </div>
      <div class="inject-logs-body">
        <div v-for="(log, idx) in logs" :key="idx" class="log-line" :class="getLogLevel(log)">
          {{ log }}
        </div>
      </div>
    </div>

    <div class="proxy-list" v-if="proxyList.length">
      <table class="proxy-table">
        <thead>
          <tr>
            <th>ID</th>
            <th>昵称</th>
            <th>本地地址</th>
            <th>服务器名称</th>
            <th>操作</th>
          </tr>
        </thead>
        <tbody>
          <tr v-for="proxy in proxyList" :key="proxy.id">
            <td>{{ proxy.id }}</td>
            <td>{{ proxy.nick_name }}</td>
            <td>{{ proxy.local_address }}:{{ proxy.local_port }}</td>
            <td>{{ proxy.server_name }}</td>
            <td>
              <div class="action-buttons">
                <button class="copy-btn"
                  @click="copyLocalAddress(`${proxy.local_address}:${proxy.local_port}`)"
                  title="复制本地地址">
                  复制
                </button>
                <button class="launch-btn shadow-btn"
                  :disabled="launchingId === proxy.id"
                  @click="launchShadowClient(proxy)"
                  title="启动白端影子端：真正拉起带窗口的白端游戏进程，登录占号并生成白端机器码">
                  <font-awesome-icon :icon="['fas','user-secret']" />
                  {{ launchingId === proxy.id && launchingKind === 'shadow' ? '启动中…' : '启动影子端' }}
                </button>
                <button class="launch-btn custom-btn"
                  :disabled="launchingId === proxy.id"
                  @click="launchCustomClient(proxy)"
                  title="检测经代理(127.0.0.1:25565)进服的自定义客户端并向其注入（白端为影子端，仅登录占号）">
                  <font-awesome-icon :icon="['fas','gamepad']" />
                  {{ launchingId === proxy.id && launchingKind === 'custom' ? '注入中…' : '注入自定义客户端' }}
                </button>
                <button class="close-btn" @click="showCloseSingleConfirm(proxy.id)">
                  关闭
                </button>
              </div>
            </td>
          </tr>
        </tbody>
      </table>
    </div>

    <div class="empty-state" v-else>
      <p v-if="loading">正在加载代理信息...</p>
      <p v-else>当前没有运行的代理服务器</p>
    </div>

    <p v-if="showCopyTip" class="copy-success-message">已为您复制本地地址到剪贴板!</p>

    <!-- 确认对话框 -->
    <Alert :show="confirmVisible" :title="confirmTitle" :message="confirmMessage" :show-cancel="true" :ok-text="'确认'"
      :cancel-text="'取消'" @ok="handleConfirmOk" @cancel="handleConfirmCancel" @close="handleConfirmCancel" />
  </div>
</template>

<script setup>
import { ref, onMounted } from 'vue'
import {
  getProxyServerInfo,
  closeProxyServer,
  launchShadow,
  launchCustom,
  getLogs,
  matrixInjectEnabled,
  matrixSkipNewbieGuide,
  matrixSkipNewsPopup,
  matrixSkipOpeningCg
} from '../../utils/Tools.js'
import useClipboard from 'vue-clipboard3'

// 复制功能
const { toClipboard } = useClipboard()
// 复制成功消息显示状态
const showCopyTip = ref(false)

// ===== 从代理行启动：白端影子端 + 自定义客户端 =====
const launchingId = ref(null)
const launchingKind = ref('') // 'shadow' | 'custom'
const launchMsg = ref('')
const launchErr = ref(false)

// ===== 实时日志（注入 / 启动影子端过程日志，取自 /api/logs）=====
const logs = ref([])
const showLogs = ref(false)
const logTimer = ref(null)

// 拉取最新日志（后端按倒序返回，最新在前）
const fetchLogs = async () => {
  try {
    const resp = await getLogs()
    if (resp && resp.code === 1 && Array.isArray(resp.data)) {
      logs.value = resp.data
    }
  } catch (e) {
    // 拉取日志失败不影响主流程
  }
}

const startLogPolling = () => {
  showLogs.value = true
  fetchLogs()
  if (logTimer.value) {
    clearInterval(logTimer.value)
  }
  logTimer.value = setInterval(fetchLogs, 800)
}

const stopLogPolling = () => {
  if (logTimer.value) {
    clearInterval(logTimer.value)
    logTimer.value = null
  }
}

// 日志级别 -> 样式类（与 Logs.vue 保持一致）
const getLogLevel = (log) => {
  if (log.includes('[Error]') || log.includes('[Fatal]')) return 'log-error'
  if (log.includes('[Warning]')) return 'log-warning'
  if (log.includes('[Debug]')) return 'log-debug'
  if (log.includes('[Information]')) return 'log-info'
  return 'log-default'
}

// 自动应用 Matrix 进阶功能（进程注入 + 启动优化）
const applyMatrixPresets = async () => {
  await matrixInjectEnabled(true)
  await matrixSkipNewbieGuide(true)
  await matrixSkipNewsPopup(true)
  await matrixSkipOpeningCg(true)
}

// 启动白端影子端：仅登录占号 + 生成白端机器码，不启动游戏窗口（不进服、不占服）
const launchShadowClient = async (proxy) => {
  if (!proxy.server_id) {
    launchMsg.value = '该代理缺少服务器 ID，无法启动白端'
    launchErr.value = true
    return
  }
  const serverId = proxy.server_id
  const name = proxy.nick_name || ''
  const mode = proxy.is_rental ? 'rental' : 'net'
  launchingId.value = proxy.id
  launchingKind.value = 'shadow'
  launchErr.value = false
  launchMsg.value = '正在启动白端影子端（启动游戏窗口并登录占号）…'
  startLogPolling()
  try {
    const data = await launchShadow(serverId, name, mode)
    if (data && data.code === 1) {
      const d = data.data || {}
      const mc = d.machine_code || ''
      const parts = []
      parts.push(d.window_ready ? '白端影子端已就位（游戏窗口已显示）' : '白端进程已启动，但窗口未在超时内出现（可能仍在加载资源）')
      if (d.pid) parts.push(`PID ${d.pid}`)
      if (d.role_name) parts.push(`角色 ${d.role_name}`)
      if (mc) parts.push(`白端机器码：${mc}`)
      launchMsg.value = parts.join('，')
      launchErr.value = !d.window_ready
    } else {
      launchMsg.value = (data && data.msg) ? `启动失败：${data.msg}` : '启动失败'
      launchErr.value = true
    }
  } catch (error) {
    launchMsg.value = '启动影子端失败：' + (error?.message || error)
    launchErr.value = true
  } finally {
    stopLogPolling()
    launchingId.value = null
    launchingKind.value = ''
  }
}

// 注入自定义客户端：检测经布吉岛代理(127.0.0.1:25565)进服的用户客户端进程并注入（白端为影子端，仅登录占号）
const launchCustomClient = async (proxy) => {
  if (!proxy.server_id) {
    launchMsg.value = '该代理缺少服务器 ID，无法注入自定义客户端'
    launchErr.value = true
    return
  }
  const serverId = proxy.server_id
  const name = proxy.nick_name || ''
  const mode = proxy.is_rental ? 'rental' : 'net'
  launchingId.value = proxy.id
  launchingKind.value = 'custom'
  launchErr.value = false
  launchMsg.value = '正在自动开启 Matrix 进阶功能…'
  startLogPolling()
  try {
    await applyMatrixPresets()
    launchMsg.value = `Matrix 已就绪，正在检测经代理(${proxy.local_address}:${proxy.local_port})进服的客户端…`
    const data = await launchCustom(serverId, name, mode)
    if (data && data.code === 1) {
      const pid = (data.data && data.data.pid) || 0
      const pname = (data.data && data.data.process_name) || '未知'
      if (data.data && data.data.injected) {
        launchMsg.value = `已定位并注入自定义客户端（PID ${pid}，${pname}），Matrix 注入成功（已在聊天栏提示「注入成功」）`
      } else {
        const reason = (data.data && data.data.reason) || '未知原因，详见下方日志'
        launchMsg.value = `注入失败：已定位客户端（PID ${pid}，${pname}），但注入未成功 —— ${reason}`
        launchErr.value = true
      }
    } else {
      // 后端把具体原因放在 data 字段（如"未检测到通过代理…连接的客户端"）
      launchMsg.value = (data && data.data) ? data.data : (data && data.msg) ? `注入失败：${data.msg}` : '注入失败'
      launchErr.value = true
    }
  } catch (error) {
    const resp = error?.response?.data
    launchMsg.value = (resp && resp.data) ? resp.data
      : (resp && resp.msg) ? `注入失败：${resp.msg}`
      : '注入失败：' + (error?.message || error)
    launchErr.value = true
  } finally {
    stopLogPolling()
    launchingId.value = null
    launchingKind.value = ''
  }
}

// 复制本地地址
const copyLocalAddress = async (address) => {
  try {
    await toClipboard(address)
    // 显示复制成功提示
    showCopyTip.value = true
    // 2秒后自动隐藏
    setTimeout(() => {
      showCopyTip.value = false
    }, 2000)
  } catch (error) {
    console.error('复制失败:', error)
  }
}

// 代理列表
const proxyList = ref([])
// 加载状态
const loading = ref(false)

// 确认对话框状态
const confirmVisible = ref(false)
const confirmTitle = ref('')
const confirmMessage = ref('')
let confirmAction = null // 存储确认后的回调函数

// 获取代理信息
const fetchProxyInfo = async () => {
  loading.value = true
  try {
    const data = await getProxyServerInfo()
    if (data.code === 1) {
      proxyList.value = data.data.proxies
    } else {
      console.error('获取代理信息失败:', data.msg)
    }
  } catch (error) {
    console.error('获取代理信息失败:', error)
  } finally {
    loading.value = false
  }
}

// 显示关闭单个代理确认
const showCloseSingleConfirm = (id) => {
  confirmTitle.value = '确认关闭代理'
  confirmMessage.value = '确定要关闭此代理服务器吗？'
  confirmAction = () => handleCloseSingle(id)
  confirmVisible.value = true
}

// 显示关闭全部代理确认
const showCloseAllConfirm = () => {
  confirmTitle.value = '确认关闭全部代理'
  confirmMessage.value = `确定要关闭所有 ${proxyList.value.length} 个代理服务器吗？`
  confirmAction = handleCloseAll
  confirmVisible.value = true
}

// 关闭单个代理
const handleCloseSingle = async (id) => {
  try {
    const data = await closeProxyServer(id)
    if (data.code === 1) {
      // 从列表中移除关闭的代理
      proxyList.value = proxyList.value.filter(proxy => proxy.id !== id)
    } else {
      console.error('关闭代理失败:', data.msg)
    }
  } catch (error) {
    console.error('关闭代理失败:', error)
  }
}

// 关闭全部代理
const handleCloseAll = async () => {
  if (proxyList.value.length === 0) return

  try {
    // 依次关闭所有代理
    for (const proxy of proxyList.value) {
      await closeProxyServer(proxy.id)
    }
    // 清空代理列表
    proxyList.value = []
  } catch (error) {
    console.error('关闭全部代理失败:', error)
  }
}

// 确认对话框 - 确认
const handleConfirmOk = () => {
  confirmVisible.value = false
  if (confirmAction) {
    confirmAction()
    confirmAction = null
  }
}

// 确认对话框 - 取消
const handleConfirmCancel = () => {
  confirmVisible.value = false
  confirmAction = null
}

// 页面加载时获取代理信息
onMounted(async () => {
  await fetchProxyInfo()
})
</script>

<style scoped>
.proxy-manager {
  max-width: 1200px;
  margin: 0 auto;
  padding: 20px;
}

h1 {
  color: var(--text-color);
  font-size: 2rem;
}

.proxy-header {
  display: flex;
  justify-content: flex-end;
  gap: 10px;
  margin-bottom: 20px;
}

.toggle-log-btn {
  background-color: var(--sidebar-active);
  color: white;
  border: none;
  padding: 10px 20px;
  border-radius: 4px;
  cursor: pointer;
  font-size: 1rem;
  transition: background-color 0.3s ease;
}

.toggle-log-btn:hover:not(:disabled) {
  opacity: 0.9;
}

.toggle-log-btn:disabled {
  background-color: var(--disabled-color);
  cursor: not-allowed;
}

/* 注入实时日志面板 */
.inject-logs {
  margin: 0 0 16px 0;
  border-radius: 8px;
  border: 1px solid var(--border-color);
  background: #0d1117;
  overflow: hidden;
}

.inject-logs-head {
  display: flex;
  justify-content: space-between;
  align-items: center;
  padding: 8px 14px;
  background: #161b22;
  color: #8b949e;
  font-size: 0.85rem;
  border-bottom: 1px solid var(--border-color);
}

.log-clear-btn {
  background: transparent;
  color: #8b949e;
  border: 1px solid var(--border-color);
  padding: 2px 10px;
  border-radius: 4px;
  cursor: pointer;
  font-size: 0.8rem;
}

.log-clear-btn:hover {
  color: var(--text-color);
}

.inject-logs-body {
  max-height: 320px;
  overflow-y: auto;
  padding: 10px 14px;
  display: flex;
  flex-direction: column;
  gap: 4px;
}

.log-line {
  font-family: monospace;
  font-size: 12.5px;
  line-height: 1.5;
  white-space: pre-wrap;
  word-break: break-all;
}

.log-info {
  color: #ffcc00;
}

.log-warning {
  color: #cc9900;
}

.log-error {
  color: #ff6b6b;
}

.log-debug {
  color: #56d4ff;
}

.log-default {
  color: #c9d1d9;
}

.close-all-btn {
  background-color: var(--danger-color);
  color: white;
  border: none;
  padding: 10px 20px;
  border-radius: 4px;
  cursor: pointer;
  font-size: 1rem;
  transition: background-color 0.3s ease;
}

.close-all-btn:hover:not(:disabled) {
  background-color: var(--danger-hover);
}

.close-all-btn:disabled {
  background-color: var(--disabled-color);
  cursor: not-allowed;
}

.proxy-stats {
  background-color: var(--sidebar-bg);
  padding: 15px;
  border-radius: 8px;
  margin-bottom: 20px;
}

.proxy-stats p {
  color: var(--text-color);
  margin: 0;
  font-size: 1rem;
}

.proxy-list {
  background-color: var(--sidebar-bg);
  border-radius: 8px;
  overflow: auto;
  max-height: calc(100vh - 300px);
  width: 100%;
  display: inline-block;
  position: relative;
}

.proxy-table {
  width: 100%;
  border-collapse: collapse;
}

.proxy-table th,
.proxy-table td {
  padding: 12px 15px;
  text-align: left;
  border-bottom: 1px solid var(--border-color);
  color: var(--text-color);
}

.proxy-table th {
  background-color: var(--header-bg);
  font-weight: 600;
  font-size: 0.95rem;
}

.proxy-table tr:last-child td {
  border-bottom: none;
}

.proxy-table tr:hover {
  background-color: var(--hover-color);
}

.action-buttons {
  display: flex;
  gap: 8px;
  flex-wrap: wrap;
}

.copy-btn {
  background-color: var(--sidebar-active);
  color: white;
  border: none;
  padding: 6px 12px;
  border-radius: 4px;
  cursor: pointer;
  font-size: 0.85rem;
  transition: background-color 0.3s ease;
}

.copy-btn:hover {
  opacity: 0.9;
}

.close-btn {
  background-color: #ff4d4f;
  color: white;
  border: none;
  padding: 6px 12px;
  border-radius: 4px;
  cursor: pointer;
  font-size: 0.85rem;
  transition: background-color 0.3s ease;
}

.close-btn:hover {
  background-color: #ff7875;
}

.empty-state {
  background-color: var(--sidebar-bg);
  padding: 40px;
  border-radius: 8px;
  text-align: center;
}

.empty-state p {
  color: var(--text-color);
  font-size: 1.1rem;
  margin: 0;
}

.launch-btn {
  background: linear-gradient(135deg, var(--accent), var(--accent-2));
  color: #070b16;
  border: none;
  padding: 6px 12px;
  border-radius: 4px;
  cursor: pointer;
  font-size: 0.85rem;
  font-weight: 600;
  white-space: nowrap;
  box-shadow: var(--shadow-glow);
  transition: transform 0.2s, filter 0.2s;
}

.launch-btn:hover:not(:disabled) {
  transform: translateY(-1px);
  filter: brightness(1.08);
}

.launch-btn:disabled {
  opacity: 0.6;
  cursor: not-allowed;
}

.launch-msg {
  margin: 0 0 16px 0;
  padding: 10px 14px;
  border-radius: 8px;
  background: var(--sidebar-bg);
  color: var(--accent);
  font-size: 0.9rem;
}

.launch-msg .msg-ico {
  margin-right: 6px;
  vertical-align: -2px;
}

.launch-msg-err {
  color: #ff7875;
}
</style>