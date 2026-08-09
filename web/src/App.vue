<script setup>
import { ref, provide, onMounted, computed } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { getThemeName, setThemeName, getNirvanaAccount, initWindowMode, minimizeWindow, closeWindow, sendMessage } from './utils/Tools'

const route = useRoute()
const router = useRouter()
const theme = ref('dark')
const account = ref('')
const showCloseIcon = ref(false)
const showMinimizeIcon = ref(false)
const showWindowControls = ref(false)

// 计算是否显示导航栏
const showNavbar = computed(() => {
  return route.path !== '/login-socket'
})

// Initialize theme from API
onMounted(async () => {
  initDragZone();
  // 中键自动滚动必须最先初始化，且不依赖任何 API 调用，
  // 否则 API 一旦异常会导致后续初始化被中断、中键滚动永远不生效。
  initAutoScroll();

  try {
    const themeName = await getThemeName().then(res => res.data);
    theme.value = themeName === 'default' ? 'dark' : themeName
    // 获取涅槃账号信息
    const accountInfo = await getNirvanaAccount().then(res => res.data);
    account.value = accountInfo.account
  } catch (error) {
    console.error('Failed to load theme/account:', error)
  }
  // 初始化消息接收
  try { initMessageReceiver() } catch (e) { console.error(e) }
  // 初始化窗口模式
  try { await initWindowMode() } catch (e) { console.error(e) }
})

function toggleTheme() {
  // Calculate next theme
  const nextTheme = theme.value === 'light' ? 'dark' : theme.value === 'dark' ? 'gray' : 'light'
  // Set theme using API
  setThemeName(nextTheme)
  // Update local state
  theme.value = nextTheme
}

function handleMinimize() {
  minimizeWindow();
}

function handleClose() {
  closeWindow();
}

provide('theme', theme)

// 初始化消息接收
const initMessageReceiver = () => {
  try {
    window.external.receiveMessage(handleMessage)
  } catch (error) {
    console.error('Failed to initialize message receiver:', error)
  }
}

// 处理接收到的消息
const handleMessage = (message) => {
  try {
    var msg = JSON.parse(message)
    console.log('Received message:', msg)
    if (msg && msg.code == 5) {
      initWindow()
    }
    // 在这里处理接收到的消息
    // 例如：根据消息类型执行不同的操作
  } catch (error) {
    console.error('Failed to handle message:', error)
  }
}


// 中键自动滚动（浏览器原生自动滚动在部分 WebView/嵌入环境失效时的兜底方案）
const initAutoScroll = () => {
  let active = false
  let anchorY = 0
  let lastY = 0
  let raf = 0
  let scroller = null

  // 就近查找真正可滚动的容器：点哪里就从哪里往上找 overflow:auto/scroll 的祖先
  const findScroller = (el) => {
    let node = el
    while (node && node !== document.body && node !== document.documentElement) {
      const style = getComputedStyle(node)
      const oy = style.overflowY
      if ((oy === 'auto' || oy === 'scroll' || oy === 'overlay') && node.scrollHeight > node.clientHeight + 1) {
        return node
      }
      node = node.parentElement
    }
    // 兜底回退到主内容区 / 文档滚动元素
    const main = document.querySelector('.main-content')
    if (main) return main
    return document.scrollingElement || document.documentElement
  }

  const onMove = (e) => { lastY = e.clientY }
  const onUp = () => {
    active = false
    cancelAnimationFrame(raf)
    document.removeEventListener('mousemove', onMove)
    document.removeEventListener('mouseup', onUp)
    document.body.style.cursor = ''
  }
  const tick = () => {
    if (!active || !scroller) return
    const dist = lastY - anchorY
    // 滚动速度随光标距锚点距离线性变化（向上/向下）
    const speed = Math.max(-55, Math.min(55, dist * 0.35))
    scroller.scrollTop += speed
    raf = requestAnimationFrame(tick)
  }

  document.addEventListener('mousedown', (e) => {
    if (e.button !== 1) return // 仅响应鼠标中键；左键交给窗口拖拽，右键交给菜单
    e.preventDefault() // 接管中键，避免与（可能缺失/冲突的）原生自动滚动冲突
    active = true
    anchorY = lastY = e.clientY
    scroller = findScroller(e.target)
    document.body.style.cursor = 'ns-resize'
    document.addEventListener('mousemove', onMove)
    document.addEventListener('mouseup', onUp)
    cancelAnimationFrame(raf)
    raf = requestAnimationFrame(tick)
  }, { passive: false })
}

// 窗口初始化
const initWindow = async () => {
  initDragZone()

  showWindowControls.value = true // 窗口控制按钮

  // 已移除授权登录拦截：不再根据账号天数强制跳转 /login-socket，启动后直接进入主界面。
  // 账号信息仍由 onMounted 中的 getNirvanaAccount() 加载，仅用于侧边栏展示。
}

const initDragZone = () => {
  const isDragging = ref(false);

  document.addEventListener('mousedown', (e) => {
    if (e.button !== 0) return; // 仅左键可拖拽窗口；中键/右键留给浏览器（自动滚动/右键菜单）
    if (e.target.nodeName !== 'DIV' && e.target.nodeName !== 'MAIN' && e.target.nodeName !== 'NAV') {
      return;
    }
    isDragging.value = true;
    // 记录鼠标在窗口内的偏移
    // 获取当前窗口位置
    sendMessage('window:drag-start');
  });

  document.addEventListener('mousemove', (e) => {
    if (!isDragging.value) {
      return;
    }
    // 发送绝对屏幕坐标，让后端计算
    sendMessage('window:drag-move', {
      sx: e.screenX,
      sy: e.screenY
    });
  });

  document.addEventListener('mouseup', () => {
    isDragging.value = false;
  });
}

</script>

<template>
  <div class="app" :class="theme">
    <!-- 窗口控制按钮 -->
    <div class="container" :class="{ 'full-width': !showNavbar }">
        <div class="window-controls" v-if="showWindowControls">
          <button class="window-btn minimize-btn" @click="handleMinimize" title="最小化">
            <font-awesome-icon :icon="['fas','minus']" />
          </button>
          <button class="window-btn close-btn" @click="handleClose" title="关闭">
            <font-awesome-icon :icon="['fas','xmark']" />
          </button>
        </div>
      <!-- 左侧导航栏 -->
      <nav class="sidebar" v-if="showNavbar">
        <div class="logo">
          <div class="logo-mark"><img src="/logo.svg" alt="Q盒" /></div>
          <div class="logo-text">
            <h2 class="brand gradient-text">Q盒</h2>
            <span class="brand-sub">Nirvana Launcher</span>
          </div>
          <router-link to="/user" v-if="account" class="logo-account">{{ account }}</router-link>
        </div>
        <ul class="nav-list">
          <li>
            <router-link to="/" active-class="active">
              <font-awesome-icon :icon="['fas','home']" class="nav-ico" /><span>主页</span>
            </router-link>
          </li>
          <li>
            <router-link to="/game-accounts" active-class="active">
              <font-awesome-icon :icon="['fas','user']" class="nav-ico" /><span>游戏账号</span>
            </router-link>
          </li>
          <li>
            <router-link to="/servers" active-class="active">
              <font-awesome-icon :icon="['fas','globe']" class="nav-ico" /><span>网络服</span>
            </router-link>
          </li>
          <li>
            <router-link to="/game-rental" active-class="active">
              <font-awesome-icon :icon="['fas','gamepad']" class="nav-ico" /><span>租赁服</span>
            </router-link>
          </li>
          <li>
            <router-link to="/skins" active-class="active">
              <font-awesome-icon :icon="['fas','paintbrush']" class="nav-ico" /><span>我的皮肤</span>
            </router-link>
          </li>
          <li>
            <router-link to="/plugins" active-class="active">
              <font-awesome-icon :icon="['fas','puzzle-piece']" class="nav-ico" /><span>插件管理</span>
            </router-link>
          </li>
          <li>
            <router-link to="/plugin-store" active-class="active">
              <font-awesome-icon :icon="['fas','cart-shopping']" class="nav-ico" /><span>插件商城</span>
            </router-link>
          </li>
          <li>
            <router-link to="/proxy-manager" active-class="active">
              <font-awesome-icon :icon="['fas','arrows-rotate']" class="nav-ico" /><span>代理管理</span>
            </router-link>
          </li>
          <li>
            <router-link to="/game-manager" active-class="active">
              <font-awesome-icon :icon="['fas','gear']" class="nav-ico" /><span>游戏管理</span>
            </router-link>
          </li>
          <li>
            <router-link to="/settings" active-class="active">
              <font-awesome-icon :icon="['fas','wrench']" class="nav-ico" /><span>系统设置</span>
            </router-link>
          </li>
          <li>
            <router-link to="/logs" active-class="active">
              <font-awesome-icon :icon="['fas','file-lines']" class="nav-ico" /><span>日志信息</span>
            </router-link>
          </li>
        </ul>

        <!-- 主题切换 -->
        <div class="theme-switch">
          <button @click="toggleTheme" class="theme-btn"
            :title="theme === 'light' ? '切换到深色' : theme === 'dark' ? '切换到灰色' : '切换到浅色'">
            <font-awesome-icon :icon="['fas', theme === 'light' ? 'moon' : theme === 'dark' ? 'sun' : 'circle']" />
          </button>
          <span class="theme-text">{{ theme === 'light' ? '浅色' : theme === 'dark' ? '深色' : '灰色' }}</span>
        </div>
      </nav>

      <!-- 主内容区 -->
      <main class="main-content">
        <router-view />
      </main>
    </div>

    <!-- 页脚 -->
    <div class="footer" v-if="showNavbar">
      <div class="footer-content">
        <p>© 涅槃科技 2020/11/2 - 至今 · <b class="gradient-text">Q盒</b> 保留所有权利.</p>
      </div>
    </div>

  </div>
</template>

<style>
/* 全局样式重置 */
* {
  margin: 0;
  padding: 0;
  box-sizing: border-box;
}

/* 主题样式（Fluent：透明底，露出 Mica 背景） */
.app.light {
  --bg-color: transparent;
  --text-color: #1a1a1a;
  --sidebar-bg: rgba(255, 255, 255, 0.55);
  --sidebar-active: rgba(110, 75, 245, 0.12);
  --border-color: rgba(0, 0, 0, 0.08);
  --ad-bg: #ffffff;
}

.app.dark {
  --bg-color: transparent;
  --text-color: #f3f3f3;
  --sidebar-bg: rgba(255, 255, 255, 0.03);
  --sidebar-active: var(--nav-active-bg);
  --border-color: var(--glass-border);
  --ad-bg: var(--surface);
}

.app.gray {
  --bg-color: transparent;
  --text-color: #e0e0e0;
  --sidebar-bg: rgba(255, 255, 255, 0.05);
  --sidebar-active: var(--nav-active-bg);
  --border-color: var(--glass-border);
  --ad-bg: var(--surface);
}

.app {
  background-color: var(--bg-color);
  color: var(--text-color);
  height: 100vh;
  overflow: hidden;
  display: flex;
  flex-direction: column;
  position: relative;
  z-index: 1;
}

/* 窗口控制按钮（Fluent 方形悬浮控件） */
.window-controls {
  position: absolute;
  top: 12px;
  right: 14px;
  display: flex;
  gap: 4px;
  z-index: 1000;
}

.window-btn {
  width: 32px;
  height: 32px;
  border-radius: var(--radius-xs);
  border: none;
  cursor: pointer;
  display: flex;
  align-items: center;
  justify-content: center;
  font-size: 13px;
  color: var(--text-color);
  background: transparent;
  transition: all 0.15s ease;
}

.minimize-btn:hover {
  background: rgba(255, 255, 255, 0.10);
}

.close-btn:hover {
  background: #c42b1c;
  color: #fff;
}

.container {
  flex: 1;
  min-height: 0;
  display: flex;
}

/* 左侧导航栏（Fluent 面板） */
.sidebar {
  width: 232px;
  background: var(--sidebar-bg);
  backdrop-filter: blur(20px) saturate(140%);
  -webkit-backdrop-filter: blur(20px) saturate(140%);
  border-right: 1px solid var(--glass-border);
  padding: 18px 12px;
  display: flex;
  flex-direction: column;
  gap: 6px;
}

.logo {
  display: flex;
  align-items: center;
  gap: 12px;
  padding: 6px 10px 16px;
  border-bottom: 1px solid var(--glass-border);
  margin-bottom: 8px;
  position: relative;
}

.logo-mark {
  width: 42px;
  height: 42px;
  border-radius: 10px;
  display: flex;
  align-items: center;
  justify-content: center;
  overflow: hidden;
  background: transparent;
  box-shadow: var(--shadow-glow);
  flex-shrink: 0;
}

.logo-mark img {
  width: 100%;
  height: 100%;
  object-fit: contain;
  display: block;
}

.logo-text {
  display: flex;
  flex-direction: column;
  line-height: 1.1;
}

.brand {
  font-size: 1.35rem;
  font-weight: 800;
  letter-spacing: 1px;
}

.brand-sub {
  font-size: 0.62rem;
  opacity: 0.5;
  letter-spacing: 0.5px;
  text-transform: uppercase;
}

.logo-account {
  position: absolute;
  right: 8px;
  bottom: 18px;
  font-size: 0.7rem;
  max-width: 90px;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  opacity: 0.8;
  color: var(--accent);
}

.nav-list {
  list-style: none;
  display: flex;
  flex-direction: column;
  gap: 2px;
  flex: 1;
}

.nav-list a {
  display: flex;
  align-items: center;
  gap: 12px;
  padding: 10px 12px;
  border-radius: var(--radius-sm);
  color: var(--text-color);
  opacity: 0.82;
  font-size: 0.92rem;
  transition: background 0.16s ease, opacity 0.16s ease;
  position: relative;
}

.nav-ico {
  font-size: 1.05rem;
  width: 20px;
  text-align: center;
  color: var(--accent);
  flex-shrink: 0;
}

.nav-list a:hover {
  opacity: 1;
  background: var(--hover-bg);
}

.nav-list a.active {
  opacity: 1;
  color: #fff;
  background: var(--nav-active-bg);
}

.nav-list a.active::before {
  content: "";
  position: absolute;
  left: 0;
  top: 8px;
  bottom: 8px;
  width: 3px;
  border-radius: 2px;
  background: var(--accent);
}

.nav-list a.active .nav-ico {
  color: #fff;
}

/* 主题切换 */
.theme-switch {
  display: flex;
  align-items: center;
  justify-content: center;
  gap: 10px;
  padding: 12px;
  border-top: 1px solid var(--glass-border);
  margin-top: 4px;
}

.theme-btn {
  background: var(--surface-2);
  border: 1px solid var(--border-strong);
  font-size: 16px;
  cursor: pointer;
  padding: 8px;
  width: 36px;
  height: 36px;
  border-radius: 50%;
  color: var(--text-color);
  display: flex;
  align-items: center;
  justify-content: center;
  transition: all 0.2s;
}

.theme-btn:hover {
  background: var(--hover-bg);
}

.theme-text {
  font-size: 0.85rem;
  color: var(--text-color);
  opacity: 0.7;
}

/* 主内容区 */
.main-content {
  flex: 1;
  min-height: 0;
  padding: 26px;
  position: relative;
  overflow-y: auto;
  height: 100%;
}

.container.full-width .main-content {
  width: 100%;
}

/* 页脚 */
.footer {
  background: var(--sidebar-bg);
  backdrop-filter: blur(18px);
  -webkit-backdrop-filter: blur(18px);
  border-top: 1px solid var(--glass-border);
  padding: 10px 20px;
  font-size: 12px;
  color: var(--text-color);
  opacity: 0.8;
}

.footer-content {
  display: flex;
  justify-content: center;
}
</style>
