<template>
  <div class="settings-page">
    <div class="settings-header">
      <h1 class="settings-title">系统设置</h1>
      <span class="settings-badge">Q盒</span>
    </div>

    <div class="settings-container">
      <!-- 自动登录配置卡片 -->
      <div class="settings-card glass">
        <h2 class="card-title">自动登录</h2>

        <div class="form-group">
          <div class="form-options">
            <div class="remember-me">
              <input v-model="isAutoLoginGame" class="form-checkbox" id="autoLoginGame" type="checkbox">
              <label class="form-checkbox-label" for="autoLoginGame">开启主动登录</label>
            </div>
          </div>
        </div>

        <div class="form-group">
          <div class="form-options">
            <div class="remember-me">
              <input v-model="autoLoginGameCookie" class="form-checkbox" id="autoLoginGameCookie" type="checkbox">
              <label class="form-checkbox-label" for="autoLoginGameCookie">开启主动登录 Cookie</label>
            </div>
          </div>
        </div>

        <div class="form-group">
          <div class="form-options">
            <div class="remember-me">
              <input v-model="isAutoLoginGame163Email" class="form-checkbox" id="autoLoginGame163Email" type="checkbox">
              <label class="form-checkbox-label" for="autoLoginGame163Email">开启主动登录 163Email</label>
            </div>
          </div>
        </div>

      </div>

      <!-- IRC 配置卡片 -->
      <div class="settings-card glass">
        <h2 class="card-title">Chat | IRC</h2>

        <div class="form-group">
          <div class="form-options">
            <div class="remember-me">
              <input v-model="ircEnabled" class="form-checkbox" id="ircEnabled" type="checkbox">
              <label class="form-checkbox-label" for="ircEnabled">是否开启</label>
            </div>
          </div>
        </div>

      </div>

      <!-- 启动配置卡片 -->
      <div class="settings-card glass">
        <h2 class="card-title">启动配置</h2>

        <div class="form-group">
          <div class="form-options">
            <div class="remember-me">
              <input v-model="useJavaW" class="form-checkbox" id="useJavaW" type="checkbox">
              <label class="form-checkbox-label" for="useJavaW">使用 JavaW [Windows Only]</label>
            </div>
          </div>
        </div>

        <div class="form-group">
          <label class="form-label">游戏内存: {{ gameMemory }}MB ({{ (gameMemory / 1024).toFixed(1) }}G)</label>
          <input v-model="gameMemory" type="range" class="form-slider" min="1024" max="18432" step="512">
          <div class="slider-labels">
            <span>1G</span>
            <span>18G</span>
          </div>
        </div>

        <div class="form-group">
          <label class="form-label">虚拟机参数</label>
          <textarea v-model="vmArgs" class="form-textarea" placeholder="输入虚拟机参数"></textarea>
        </div>

        <div class="form-group">
          <label class="form-label">游戏参数</label>
          <textarea v-model="gameArguments" class="form-textarea" placeholder="输入游戏参数"></textarea>
        </div>
      </div>

      <!-- Matrix 进阶功能卡片 -->
      <div class="settings-card glass matrix-card">
        <h2 class="card-title">
          <span class="matrix-dot"></span> Matrix 进阶功能
        </h2>
        <p class="card-hint">面向《我的世界》中国版布吉岛服务器的辅助能力，需配合白端启动使用。</p>

        <div class="form-group">
          <div class="form-options">
            <div class="remember-me">
              <input v-model="matrixInject" class="form-checkbox" id="matrixInject" type="checkbox">
              <label class="form-checkbox-label" for="matrixInject">进程注入（自动检测我的世界盒子并注入 Native 协议 Hook）</label>
            </div>
          </div>
        </div>

        <div class="form-group" v-if="matrixInject">
          <div class="form-options">
            <div class="remember-me">
              <input v-model="injectWhiteClient" class="form-checkbox" id="injectWhiteClient" type="checkbox">
              <label class="form-checkbox-label" for="injectWhiteClient">同时注入白端进程（不推荐）</label>
            </div>
          </div>
          <p class="card-hint">影子端模式下白端只负责登录认证，本身不需要 Hook。布吉岛反作弊会扫描游戏进程已加载的模块，注入 QBoxHook.dll 会被判定为外挂。保持关闭即可，Hook 只注入真正游玩的自定义客户端。</p>
        </div>

        <div class="form-group" v-if="matrixInject">
          <label class="form-label">盒子进程名（逗号分隔）</label>
          <input v-model="boxProcessNames" class="form-input" placeholder="MinecraftBox.exe,我的世界盒子.exe,mcbox.exe">
        </div>

        <div class="form-group" v-if="matrixInject">
          <label class="form-label">Native 协议 Hook DLL 路径</label>
          <input v-model="hookDllPath" class="form-input" placeholder="如 C:\path\to\matrix_hook.dll">
        </div>

        <div class="form-divider"></div>

        <div class="form-group">
          <div class="form-options">
            <div class="remember-me">
              <input v-model="skipNewbie" class="form-checkbox" id="skipNewbie" type="checkbox">
              <label class="form-checkbox-label" for="skipNewbie">启动优化：拦截新手引导</label>
            </div>
          </div>
        </div>

        <div class="form-group">
          <div class="form-options">
            <div class="remember-me">
              <input v-model="skipNews" class="form-checkbox" id="skipNews" type="checkbox">
              <label class="form-checkbox-label" for="skipNews">启动优化：拦截新闻弹窗</label>
            </div>
          </div>
        </div>

        <div class="form-group">
          <div class="form-options">
            <div class="remember-me">
              <input v-model="skipOpening" class="form-checkbox" id="skipOpening" type="checkbox">
              <label class="form-checkbox-label" for="skipOpening">启动优化：拦截开场 CG</label>
            </div>
          </div>
        </div>

        <div class="form-divider"></div>

        <div class="form-group">
          <label class="form-label">布吉岛 Native 机器码伪装</label>
          <div class="select-wrap">
            <select v-model="bukkitMode" class="form-select">
              <option value="None">关闭（使用原始机器码）</option>
              <option value="Random">随机生成</option>
              <option value="Custom">自定义</option>
            </select>
          </div>
        </div>

        <div class="form-group" v-if="bukkitMode === 'Custom'">
          <label class="form-label">自定义机器码值</label>
          <input v-model="bukkitValue" class="form-input" placeholder="输入自定义机器码">
        </div>

        <div class="form-divider"></div>

        <p class="card-hint">白端影子端 + 自定义客户端流程：先在代理页"启动影子端"登录占号；再用你自己的启动器(如 PCL)连接代理 <code>127.0.0.1:25565</code> 进服；最后点"注入自定义客户端"完成注入（完全复用白端机器码）。</p>
      </div>

      <!-- 其它配置卡片 -->
      <div class="settings-card glass">
        <h2 class="card-title">其它配置</h2>

        <div class="form-group">
          <div class="form-options">
            <div class="remember-me">
              <input v-model="autoUpdatePlugin" class="form-checkbox" id="autoUpdatePlugin" type="checkbox">
              <label class="form-checkbox-label" for="autoUpdatePlugin">自动更新插件</label>
            </div>
          </div>
        </div>

      </div>

    </div>
  </div>
</template>

<script setup>
import { ref, onMounted, watch, nextTick } from 'vue'
import { Message } from '../utils/message.js'
import {
  chatEnable, jvmArgs, gameArgs, gameMemory as setGameMemory, getSettings, autoLoginGame,
  autoLoginGame163Email, setUseJavaW, autoLoginGameCookie as setAutoLoginGameCookie,
  autoUpdatePlugin as setAutoUpdatePlugin,
  matrixInjectEnabled, matrixInjectWhiteClient, matrixBoxProcessNames, matrixHookDllPath,
  matrixSkipNewbieGuide, matrixSkipNewsPopup, matrixSkipOpeningCg,
  bukkitSpoofMode, bukkitSpoofValue
} from '../utils/Tools.js'

const vmArgs = ref('')
const gameArguments = ref('')
const gameMemory = ref('')
const useJavaW = ref(false)
const ircEnabled = ref(false)
const isAutoLoginGame = ref(false)
const isAutoLoginGame163Email = ref(false)
const autoLoginGameCookie = ref(false)
const isInitialLoading = ref(true)
const autoUpdatePlugin = ref(false)

// Matrix 状态
const matrixInject = ref(false)
const injectWhiteClient = ref(false)
const boxProcessNames = ref('')
const hookDllPath = ref('')
const skipNewbie = ref(false)
const skipNews = ref(false)
const skipOpening = ref(false)
const bukkitMode = ref('None')
const bukkitValue = ref('')

// 监听 IRC 开启状态变化
watch(ircEnabled, (newValue) => {
  if (!isInitialLoading.value) handleChatEnable(newValue)
})

// 监听虚拟机参数变化
watch(vmArgs, (newValue) => {
  if (!isInitialLoading.value) handleJvmArgs(newValue)
})

// 监听游戏参数变化
watch(gameArguments, (newValue) => {
  if (!isInitialLoading.value) handleGameArgs(newValue)
})

// 监听游戏内存变化
watch(gameMemory, (newValue) => {
  if (!isInitialLoading.value) handleGameMemory(newValue)
})

// 监听自动登录状态变化
watch(isAutoLoginGame, (newValue) => {
  if (!isInitialLoading.value) handleAutoLoginGame(newValue)
})

// 监听自动登录163Email状态变化
watch(isAutoLoginGame163Email, (newValue) => {
  if (!isInitialLoading.value) handleAutoLoginGame163Email(newValue)
})

// 监听自动登录Cookie状态变化
watch(autoLoginGameCookie, (newValue) => {
  if (!isInitialLoading.value) handleAutoLoginGameCookie(newValue)
})

// 监听使用JavaW状态变化
watch(useJavaW, (newValue) => {
  if (!isInitialLoading.value) handleUseJavaW(newValue)
})

// 监听自动更新插件状态变化
watch(autoUpdatePlugin, (newValue) => {
  if (!isInitialLoading.value) handleAutoUpdatePlugin(newValue)
})

// Matrix 监听
watch(matrixInject, (v) => { if (!isInitialLoading.value) handleMatrixInject(v) })
watch(injectWhiteClient, (v) => { if (!isInitialLoading.value) handleInjectWhiteClient(v) })
watch(boxProcessNames, (v) => { if (!isInitialLoading.value) handleBoxProcessNames(v) })
watch(hookDllPath, (v) => { if (!isInitialLoading.value) handleHookDllPath(v) })
watch(skipNewbie, (v) => { if (!isInitialLoading.value) handleSkipNewbie(v) })
watch(skipNews, (v) => { if (!isInitialLoading.value) handleSkipNews(v) })
watch(skipOpening, (v) => { if (!isInitialLoading.value) handleSkipOpening(v) })
watch(bukkitMode, (v) => { if (!isInitialLoading.value) handleBukkitMode(v) })
watch(bukkitValue, (v) => { if (!isInitialLoading.value) handleBukkitValue(v) })

onMounted(() => {
  loadSettings()
})

const loadSettings = async () => {
  try {
    const data = await getSettings()
    if (data.code === 1) {
      const d = data.data
      vmArgs.value = d.jvmArgs || ''
      gameArguments.value = d.gameArgs || ''
      gameMemory.value = d.gameMemory || '4096'
      useJavaW.value = d.useJavaW || false
      ircEnabled.value = d.chatEnable || false
      isAutoLoginGame.value = d.autoLoginGame || false
      autoLoginGameCookie.value = d.autoLoginGameCookie || false
      isAutoLoginGame163Email.value = d.autoLoginGame163Email || false
      autoUpdatePlugin.value = d.autoUpdatePlugin || false
      // Matrix
      matrixInject.value = d.matrix_inject_enabled || false
      injectWhiteClient.value = d.matrix_inject_white_client || false
      boxProcessNames.value = d.matrix_box_process_names || ''
      hookDllPath.value = d.matrix_hook_dll_path || ''
      skipNewbie.value = d.matrix_skip_newbie_guide || false
      skipNews.value = d.matrix_skip_news_popup || false
      skipOpening.value = d.matrix_skip_opening_cg || false
      bukkitMode.value = d.bukkit_native_mc_spoof_mode || 'None'
      bukkitValue.value = d.bukkit_native_mc_spoof_value || ''
    } else {
      Message.warning(data.msg || '加载设置失败')
    }
  } catch (error) {
    Message.error('加载设置失败，请检查网络连接')
  } finally {
    await nextTick()
    isInitialLoading.value = false
  }
}

const handleChatEnable = async (value) => {
  try {
    const data = await chatEnable(value ? "true" : "false")
    if (data.code === 1) Message.success(data.msg || '设置成功')
    else Message.warning(data.msg || '设置失败')
  } catch (error) { Message.error('设置失败，请检查网络连接') }
}

const handleJvmArgs = async (value) => {
  try {
    const data = await jvmArgs(value)
    if (data.code === 1) Message.success(data.msg || '设置成功')
    else Message.warning(data.msg || '设置失败')
  } catch (error) { Message.error('设置失败，请检查网络连接') }
}

const handleGameArgs = async (value) => {
  try {
    const data = await gameArgs(value)
    if (data.code === 1) Message.success(data.msg || '设置成功')
    else Message.warning(data.msg || '设置失败')
  } catch (error) { Message.error('设置失败，请检查网络连接') }
}

const handleGameMemory = async (value) => {
  try {
    const data = await setGameMemory(value)
    if (data.code === 1) Message.success(data.msg || '设置成功')
    else Message.warning(data.msg || '设置失败')
  } catch (error) { Message.error('设置失败，请检查网络连接') }
}

const handleAutoLoginGame = async (value) => {
  try {
    const data = await autoLoginGame(value ? "true" : "false")
    if (data.code === 1) Message.success(data.msg || '设置成功')
    else Message.warning(data.msg || '设置失败')
  } catch (error) { Message.error('设置失败，请检查网络连接') }
}

const handleAutoLoginGame163Email = async (value) => {
  try {
    const data = await autoLoginGame163Email(value ? "true" : "false")
    if (data.code === 1) Message.success(data.msg || '设置成功')
    else Message.warning(data.msg || '设置失败')
  } catch (error) { Message.error('设置失败，请检查网络连接') }
}

const handleUseJavaW = async (value) => {
  try {
    const data = await setUseJavaW(value ? "true" : "false")
    if (data.code === 1) Message.success(data.msg || '设置成功')
    else Message.warning(data.msg || '设置失败')
  } catch (error) { Message.error('设置失败，请检查网络连接') }
}

const handleAutoLoginGameCookie = async (value) => {
  try {
    const data = await setAutoLoginGameCookie(value ? "true" : "false")
    if (data.code === 1) Message.success(data.msg || '设置成功')
    else Message.warning(data.msg || '设置失败')
  } catch (error) { Message.error('设置失败，请检查网络连接') }
}

const handleAutoUpdatePlugin = async (value) => {
  try {
    const data = await setAutoUpdatePlugin(value ? "true" : "false")
    if (data.code === 1) Message.success(data.msg || '设置成功')
    else Message.warning(data.msg || '设置失败')
  } catch (error) { Message.error('设置失败，请检查网络连接') }
}

// Matrix 处理
const handleMatrixInject = async (value) => {
  try {
    const data = await matrixInjectEnabled(value ? "true" : "false")
    if (data.code === 1) Message.success(data.msg || '设置成功')
    else Message.warning(data.msg || '设置失败')
  } catch (error) { Message.error('设置失败，请检查网络连接') }
}

const handleInjectWhiteClient = async (value) => {
  try {
    const data = await matrixInjectWhiteClient(value ? "true" : "false")
    if (data.code === 1) Message.success(value ? '已开启白端注入（可能被反作弊检测）' : '已关闭白端注入')
    else Message.warning(data.msg || '设置失败')
  } catch (error) { Message.error('设置失败，请检查网络连接') }
}

const handleBoxProcessNames = async (value) => {
  try {
    const data = await matrixBoxProcessNames(value)
    if (data.code === 1) Message.success(data.msg || '设置成功')
    else Message.warning(data.msg || '设置失败')
  } catch (error) { Message.error('设置失败，请检查网络连接') }
}

const handleHookDllPath = async (value) => {
  try {
    const data = await matrixHookDllPath(value)
    if (data.code === 1) Message.success(data.msg || '设置成功')
    else Message.warning(data.msg || '设置失败')
  } catch (error) { Message.error('设置失败，请检查网络连接') }
}

const handleSkipNewbie = async (value) => {
  try {
    const data = await matrixSkipNewbieGuide(value ? "true" : "false")
    if (data.code === 1) Message.success(data.msg || '设置成功')
    else Message.warning(data.msg || '设置失败')
  } catch (error) { Message.error('设置失败，请检查网络连接') }
}

const handleSkipNews = async (value) => {
  try {
    const data = await matrixSkipNewsPopup(value ? "true" : "false")
    if (data.code === 1) Message.success(data.msg || '设置成功')
    else Message.warning(data.msg || '设置失败')
  } catch (error) { Message.error('设置失败，请检查网络连接') }
}

const handleSkipOpening = async (value) => {
  try {
    const data = await matrixSkipOpeningCg(value ? "true" : "false")
    if (data.code === 1) Message.success(data.msg || '设置成功')
    else Message.warning(data.msg || '设置失败')
  } catch (error) { Message.error('设置失败，请检查网络连接') }
}

const handleBukkitMode = async (value) => {
  try {
    const data = await bukkitSpoofMode(value)
    if (data.code === 1) Message.success(data.msg || '设置成功')
    else Message.warning(data.msg || '设置失败')
  } catch (error) { Message.error('设置失败，请检查网络连接') }
}

const handleBukkitValue = async (value) => {
  try {
    const data = await bukkitSpoofValue(value)
    if (data.code === 1) Message.success(data.msg || '设置成功')
    else Message.warning(data.msg || '设置失败')
  } catch (error) { Message.error('设置失败，请检查网络连接') }
}

</script>

<style scoped>
.settings-page {
  padding: 40px;
  box-sizing: border-box;
  background-color: var(--bg-color);
  color: var(--text-color);
  min-height: 100%;
}

.settings-header {
  display: flex;
  align-items: center;
  gap: 14px;
  margin-bottom: 36px;
}

.settings-title {
  font-size: 2rem;
  font-weight: 800;
  color: var(--text-color);
}

.settings-badge {
  padding: 4px 14px;
  border-radius: 999px;
  font-size: 0.75rem;
  letter-spacing: 1px;
  background: linear-gradient(135deg, var(--accent), var(--accent-2));
  color: #070b16;
  font-weight: 700;
  box-shadow: var(--shadow-glow);
}

.settings-container {
  max-width: 1200px;
  margin: 0 auto;
  display: flex;
  flex-direction: column;
  gap: 26px;
}

.settings-card {
  background-color: var(--sidebar-bg);
  backdrop-filter: blur(18px) saturate(140%);
  -webkit-backdrop-filter: blur(18px) saturate(140%);
  border-radius: var(--radius);
  box-shadow: var(--shadow);
  padding: 30px;
  border: 1px solid var(--glass-border);
}

.card-title {
  font-size: 1.4rem;
  font-weight: 700;
  margin-bottom: 20px;
  color: var(--text-color);
  display: flex;
  align-items: center;
  gap: 10px;
}

.card-hint {
  font-size: 0.85rem;
  opacity: 0.6;
  margin: -10px 0 18px;
  line-height: 1.6;
}

.matrix-card {
  border-color: rgba(34, 211, 238, 0.35);
  box-shadow: 0 10px 40px rgba(34, 211, 238, 0.12);
}

.matrix-dot {
  width: 10px;
  height: 10px;
  border-radius: 50%;
  background: linear-gradient(135deg, var(--accent), var(--accent-2));
  box-shadow: 0 0 10px var(--accent);
  animation: pulseGlow 2.4s ease-in-out infinite;
}

.form-group {
  margin-bottom: 22px;
}

.form-label {
  display: block;
  font-size: 0.95rem;
  font-weight: 500;
  margin-bottom: 8px;
  color: var(--text-color);
}

.form-input,
.form-select {
  width: 100%;
  padding: 11px 14px;
  border: 1px solid var(--glass-border);
  border-radius: var(--radius-xs);
  background: rgba(0, 0, 0, 0.25);
  color: var(--text-color);
  font-size: 0.92rem;
  transition: all 0.25s ease;
}

.form-input:focus,
.form-select:focus {
  outline: none;
  border-color: var(--accent);
  box-shadow: 0 0 0 3px var(--accent-soft);
}

.select-wrap {
  position: relative;
}

.form-select {
  appearance: none;
  cursor: pointer;
}

.form-textarea {
  width: 100%;
  padding: 12px;
  border: 1px solid var(--glass-border);
  border-radius: var(--radius-xs);
  background: rgba(0, 0, 0, 0.25);
  color: var(--text-color);
  font-size: 0.9rem;
  resize: vertical;
  min-height: 80px;
}

.form-textarea:focus {
  outline: none;
  border-color: var(--accent);
  box-shadow: 0 0 0 3px var(--accent-soft);
}

.form-options {
  display: flex;
  align-items: center;
}

.remember-me {
  display: flex;
  align-items: center;
}

.form-checkbox {
  width: 18px;
  height: 18px;
  margin-right: 10px;
  accent-color: var(--accent);
  cursor: pointer;
}

.form-checkbox-label {
  font-size: 0.92rem;
  color: var(--text-color);
  opacity: 0.85;
  cursor: pointer;
}

.form-divider {
  height: 1px;
  background: var(--glass-border);
  margin: 6px 0 22px;
}

.form-slider {
  width: 100%;
  margin: 10px 0;
  accent-color: var(--accent);
  cursor: pointer;
}

.slider-labels {
  display: flex;
  justify-content: space-between;
  font-size: 0.8rem;
  color: var(--text-color);
  opacity: 0.6;
  margin-top: 5px;
}

@media (max-width: 768px) {
  .settings-page { padding: 20px; }
  .settings-card { padding: 22px; }
}
</style>
