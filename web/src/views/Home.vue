<template>
  <div class="home">
    <!-- Hero -->
    <section class="hero glass fade-up">
      <div class="hero-glow"></div>
      <div class="hero-content">
        <div class="hero-badge">Nirvana Launcher</div>
        <h1 class="hero-title">欢迎使用 <span class="gradient-text">Q盒</span></h1>
        <p class="hero-desc">
          Q盒 是一款功能强大的《我的世界》中国版启动器，集账号管理、服务器管理、插件生态与代理加速于一体，让开局更轻松。
        </p>
        <div class="hero-actions">
          <router-link to="/game-accounts" class="btn-primary">管理游戏账号</router-link>
          <router-link to="/servers" class="btn-ghost">浏览网络服</router-link>
        </div>
      </div>
    </section>

    <!-- 功能卡片 -->
    <section class="feature-grid">
      <router-link to="/game-accounts" class="feature-card glass">
        <font-awesome-icon :icon="['fas','user']" class="feature-ico" />
        <h3>游戏账号</h3>
        <p>4399 / 网易邮箱 / 手机 多方式登录，凭据安全托管。</p>
      </router-link>
      <router-link to="/servers" class="feature-card glass">
        <font-awesome-icon :icon="['fas','globe']" class="feature-ico" />
        <h3>网络服</h3>
        <p>一键进入官方网络服务器，自动缓存角色与资源。</p>
      </router-link>
      <router-link to="/game-rental" class="feature-card glass">
        <font-awesome-icon :icon="['fas','gamepad']" class="feature-ico" />
        <h3>租赁服</h3>
        <p>私人租赁服务器管理，随时创建角色与开关实例。</p>
      </router-link>
      <router-link to="/skins" class="feature-card glass">
        <font-awesome-icon :icon="['fas','paintbrush']" class="feature-ico" />
        <h3>我的皮肤</h3>
        <p>浏览、预览并一键切换你的专属游戏皮肤。</p>
      </router-link>
      <router-link to="/plugins" class="feature-card glass">
        <font-awesome-icon :icon="['fas','puzzle-piece']" class="feature-ico" />
        <h3>插件管理</h3>
        <p>本地插件开关与自动更新，扩展游戏能力。</p>
      </router-link>
      <router-link to="/plugin-store" class="feature-card glass">
        <font-awesome-icon :icon="['fas','cart-shopping']" class="feature-ico" />
        <h3>插件商城</h3>
        <p>海量社区插件，一键安装即可使用。</p>
      </router-link>
      <router-link to="/proxy-manager" class="feature-card glass">
        <font-awesome-icon :icon="['fas','arrows-rotate']" class="feature-ico" />
        <h3>代理管理</h3>
        <p>本地代理转发，解决进服与匹配问题。</p>
      </router-link>
      <router-link to="/settings" class="feature-card glass">
        <font-awesome-icon :icon="['fas','wrench']" class="feature-ico" />
        <h3>系统设置</h3>
        <p>内存、JVM 参数、进阶 Matrix 功能一应俱全。</p>
      </router-link>
    </section>

    <!-- 广告位 -->
    <section class="ads" v-if="adData && (adData.ad1 || adData.ad2 || adData.ad3)">
      <div class="ad-card glass" v-if="adData && adData.ad1">
        <h3>{{ adData.ad1.name || '广告位 1' }}</h3>
        <p>{{ adData.ad1.text || '这里可以放置广告内容，展示您的产品或服务。' }}</p>
      </div>
      <div class="ad-card glass" v-if="adData && adData.ad2">
        <h3>{{ adData.ad2.name || '广告位 2' }}</h3>
        <p>{{ adData.ad2.text || '这里可以放置广告内容，展示您的产品或服务。' }}</p>
      </div>
      <div class="ad-card glass" v-if="adData && adData.ad3">
        <h3>{{ adData.ad3.name || '广告位 3' }}</h3>
        <p>{{ adData.ad3.text || '这里可以放置广告内容，展示您的产品或服务。' }}</p>
      </div>
    </section>

    <!-- 主题拖拽 -->
    <section class="drag-drop-area glass" @dragover.prevent @drop.prevent="handleFileDrop">
      <div class="drag-drop-content">
        <font-awesome-icon :icon="['fas','mask']" class="drag-ico" />
        <p class="drag-drop-text">拖拽 主题 文件到此处</p>
        <p class="drag-drop-subtext">或点击选择文件</p>
        <a href="http://npyyds.top/fantnel/theme" target="_blank">
          <p class="drag-drop-subtext">下载主题，请前往 <b>涅槃科技</b> 下载</p>
        </a>
        <input type="file" accept=".fant.json" class="hidden" ref="fileInput" @change="handleFileSelect">
        <button class="drag-drop-button" @click="$refs.fileInput.click()">选择 主题 文件</button>
      </div>
    </section>

    <Alert :show="showModal" :message="modalMessage" title="提示" @ok="reload()" />
  </div>
</template>

<script setup>
import { ref, onMounted } from 'vue'
import { getHome_Info, setThemeSwitch } from '../utils/Tools.js'

const showModal = ref(false)
const modalMessage = ref('')

// 广告数据
const adData = ref({
  ad1: { name: '', text: '' },
  ad2: { name: '', text: '' },
  ad3: { name: '', text: '' }
})

// 处理文件拖拽
const handleFileDrop = (event) => {
  const files = event.dataTransfer.files
  if (files.length > 0) {
    handleFile(files[0])
  }
}

// 处理文件选择
const handleFileSelect = (event) => {
  const files = event.target.files
  if (files.length > 0) {
    handleFile(files[0])
  }
}

// 处理文件
const handleFile = (file) => {
  if (file.name.endsWith('.fant.json')) {
    const reader = new FileReader()
    reader.onload = (e) => {
      try {
        showModal.value = true
        modalMessage.value = '正在应用主题，请稍后...'
        var json = JSON.parse(e.target.result)
        setThemeSwitch(json).then(data => {
          modalMessage.value = data.msg
        })
      } catch (error) {
        console.error('Q盒 主题 解析错误:', error)
        alert('Q盒 主题 文件解析失败，请检查文件格式。')
      }
    }
    reader.onerror = () => {
      alert('文件读取失败，请重试。')
    }
    reader.readAsText(file)
  } else {
    alert('请选择 Q盒 主题 格式的文件。')
  }
}

const reload = () => {
  location.reload(true);
}

// 获取首页数据
onMounted(async () => {
  try {
    const data = await getHome_Info()
    adData.value = data
  } catch (error) {
    console.error('获取首页数据失败:', error)
  }
})
</script>

<style scoped>
.home {
  max-width: 1200px;
  margin: 0 auto;
  padding: 8px;
}

/* Hero */
.hero {
  position: relative;
  overflow: hidden;
  padding: 48px 44px;
  margin-bottom: 28px;
  border-radius: var(--radius);
}

.hero-glow {
  position: absolute;
  top: -120px;
  right: -80px;
  width: 360px;
  height: 360px;
  background: radial-gradient(circle, var(--accent), transparent 70%);
  filter: blur(60px);
  opacity: 0.5;
  pointer-events: none;
}

.hero-content {
  position: relative;
  z-index: 1;
}

.hero-badge {
  display: inline-block;
  padding: 5px 14px;
  border-radius: 999px;
  font-size: 0.72rem;
  letter-spacing: 1px;
  text-transform: uppercase;
  background: var(--accent-soft);
  border: 1px solid var(--glass-border);
  color: var(--accent);
  margin-bottom: 16px;
}

.hero-title {
  font-size: 2.6rem;
  font-weight: 800;
  margin-bottom: 14px;
  letter-spacing: 0.5px;
}

.hero-desc {
  font-size: 1.02rem;
  line-height: 1.7;
  max-width: 620px;
  opacity: 0.8;
  margin-bottom: 26px;
}

.hero-actions {
  display: flex;
  gap: 14px;
  flex-wrap: wrap;
}

.btn-primary {
  padding: 12px 26px;
  border-radius: var(--radius-sm);
  font-weight: 700;
  color: #070b16;
  background: linear-gradient(135deg, var(--accent), var(--accent-2));
  box-shadow: var(--shadow-glow);
  transition: all 0.25s ease;
}

.btn-primary:hover {
  transform: translateY(-2px);
  box-shadow: var(--shadow-glow-2);
  filter: brightness(1.05);
}

.btn-ghost {
  padding: 12px 26px;
  border-radius: var(--radius-sm);
  font-weight: 600;
  color: var(--text-color);
  background: var(--glass-strong);
  border: 1px solid var(--glass-border);
  transition: all 0.25s ease;
}

.btn-ghost:hover {
  background: var(--accent-soft);
  transform: translateY(-2px);
}

/* 功能网格 */
.feature-grid {
  display: grid;
  grid-template-columns: repeat(auto-fit, minmax(240px, 1fr));
  gap: 18px;
  margin-bottom: 28px;
}

.feature-card {
  display: block;
  padding: 24px;
  border-radius: var(--radius);
  color: var(--text-color);
  transition: all 0.28s cubic-bezier(0.22, 1, 0.36, 1);
}

.feature-card:hover {
  transform: translateY(-6px);
  box-shadow: var(--shadow-glow);
  border-color: var(--accent);
}

.feature-ico {
  font-size: 1.8rem;
  display: block;
  margin-bottom: 14px;
}

.feature-card h3 {
  font-size: 1.15rem;
  margin-bottom: 8px;
}

.feature-card p {
  font-size: 0.88rem;
  line-height: 1.6;
  opacity: 0.7;
}

/* 广告位 */
.ads {
  display: grid;
  grid-template-columns: repeat(auto-fit, minmax(200px, 1fr));
  gap: 15px;
  margin-bottom: 28px;
}

.ad-card {
  padding: 16px;
  border-radius: var(--radius-sm);
  font-size: 0.9rem;
  opacity: 0.85;
}

.ad-card h3 {
  margin-bottom: 8px;
  font-size: 1rem;
}

/* 拖拽区 */
.drag-drop-area {
  padding: 30px;
  margin-bottom: 20px;
  text-align: center;
  transition: border-color 0.3s ease;
}

.drag-drop-area:hover {
  border-color: var(--accent);
}

.drag-ico {
  font-size: 2rem;
  display: block;
  margin-bottom: 10px;
}

.drag-drop-text {
  font-size: 1.05rem;
  margin-bottom: 6px;
}

.drag-drop-subtext {
  font-size: 0.85rem;
  opacity: 0.6;
  margin-bottom: 14px;
}

.drag-drop-subtext a {
  color: var(--accent);
  text-decoration: none;
}

.drag-drop-subtext a:hover {
  text-decoration: underline;
}

.hidden {
  display: none;
}

.drag-drop-button {
  padding: 10px 22px;
  color: #070b16;
  border: none;
  border-radius: var(--radius-sm);
  font-weight: 700;
  background: linear-gradient(135deg, var(--accent), var(--accent-2));
  cursor: pointer;
  transition: all 0.25s ease;
}

.drag-drop-button:hover {
  transform: translateY(-2px);
  box-shadow: var(--shadow-glow);
}
</style>
