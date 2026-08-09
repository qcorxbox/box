<template>
  <div class="login-page">
    <div class="login-orb orb-1"></div>
    <div class="login-orb orb-2"></div>

    <div class="login-container glass fade-up">
      <div class="login-header">
        <div class="brand-badge">Q</div>
        <h1 class="login-title gradient-text">Q盒</h1>
        <p class="login-subtitle">登录以解锁全部功能</p>
      </div>

      <div class="login-form">
        <form @submit.prevent="toLogin">
          <div class="form-group">
            <label class="form-label" for="Account">账号</label>
            <input v-model="account" class="form-input" id="Account" placeholder="请输入您的账号" type="text" required>
          </div>

          <div class="form-group">
            <label class="form-label" for="Password">密码</label>
            <input v-model="password" class="form-input" id="Password" placeholder="请输入您的密码" type="password" required>
          </div>

          <button class="login-button" type="submit">
            登 录
          </button>

          <div class="login-footer">
            <span class="copyright">© 涅槃科技</span>
            <div class="support-links">
              <a class="support-link" href="http://npyyds.top/" target="_block">注册账号</a>
              <a class="support-link" href="http://npyyds.top/shop" target="_block">涅槃商城</a>
            </div>
          </div>
        </form>
      </div>
    </div>
  </div>
</template>

<script setup>
import { ref, onMounted } from 'vue'
import { loginNirvana, getNirvanaAccount } from '../../utils/Tools.js'
import { Message } from '../../utils/message.js'

const account = ref('')
const password = ref('')

const toLogin = async () => {
  try {
    const data = await loginNirvana(account.value, password.value);
    if (data.code === 1) {
      const accountData = await getNirvanaAccount();
      if (accountData.code === 1) {
        if (accountData.data.days > 0) {
          Message.success(data.msg || '登录成功')
          window.location.href = '/user'
        } else {
          Message.warning('账号没有天数，无法登录')
        }
      } else {
        Message.warning(accountData.msg || '获取账号信息失败')
      }
    } else {
      Message.warning(data.msg || '登录失败')
    }
  } catch (error) {
    Message.error('登录失败，请检查网络连接')
  }
}

onMounted(() => {
  getNirvanaAccount().then(data => {
    if (data.code == 1 && data.data.days > 0) {
      window.location.href = '/'
    }
  })
})
</script>

<style scoped>
.login-page {
  min-height: 100vh;
  display: flex;
  align-items: center;
  justify-content: center;
  padding: 20px;
  position: relative;
  overflow: hidden;
}

.login-orb {
  position: absolute;
  border-radius: 50%;
  filter: blur(60px);
  opacity: 0.55;
  animation: float 14s ease-in-out infinite alternate;
}

.orb-1 {
  width: 360px;
  height: 360px;
  background: radial-gradient(circle, var(--accent), transparent 70%);
  top: -80px;
  left: -60px;
}

.orb-2 {
  width: 320px;
  height: 320px;
  background: radial-gradient(circle, var(--accent-2), transparent 70%);
  bottom: -70px;
  right: -50px;
  animation-delay: -6s;
}

@keyframes float {
  from { transform: translate(0, 0) scale(1); }
  to { transform: translate(40px, 30px) scale(1.12); }
}

.login-container {
  width: 100%;
  max-width: 440px;
  padding: 44px 40px;
  position: relative;
  z-index: 2;
  transform: translateY(-6%);
}

.login-header {
  text-align: center;
  margin-bottom: 32px;
}

.brand-badge {
  width: 56px;
  height: 56px;
  margin: 0 auto 16px;
  border-radius: 16px;
  display: flex;
  align-items: center;
  justify-content: center;
  font-size: 1.9rem;
  font-weight: 800;
  color: #070b16;
  background: linear-gradient(135deg, var(--accent), var(--accent-2));
  box-shadow: var(--shadow-glow);
}

.login-title {
  font-size: 2.2rem;
  font-weight: 800;
  letter-spacing: 2px;
  margin-bottom: 8px;
}

.login-subtitle {
  font-size: 0.95rem;
  color: var(--text-color);
  opacity: 0.6;
}

.login-form {
  width: 100%;
}

.form-group {
  margin-bottom: 22px;
}

.form-label {
  display: block;
  margin-bottom: 8px;
  font-size: 0.88rem;
  font-weight: 500;
  color: var(--text-color);
}

.form-input {
  width: 100%;
  padding: 13px 16px;
  border: 1px solid var(--glass-border);
  border-radius: var(--radius-sm);
  background: rgba(0, 0, 0, 0.25);
  color: var(--text-color);
  font-size: 1rem;
  transition: all 0.25s ease;
}

.form-input::placeholder {
  color: rgba(232, 236, 244, 0.35);
}

.form-input:focus {
  outline: none;
  border-color: var(--accent);
  box-shadow: 0 0 0 3px var(--accent-soft);
}

.login-button {
  width: 100%;
  margin-top: 6px;
  padding: 14px;
  background: linear-gradient(135deg, var(--accent), var(--accent-2));
  color: #070b16;
  border: none;
  border-radius: var(--radius-sm);
  font-size: 1.05rem;
  font-weight: 700;
  letter-spacing: 4px;
  cursor: pointer;
  transition: all 0.25s ease;
  box-shadow: var(--shadow-glow);
}

.login-button:hover {
  transform: translateY(-2px);
  box-shadow: var(--shadow-glow-2);
  filter: brightness(1.05);
}

.login-button:active {
  transform: translateY(0);
}

.login-footer {
  display: flex;
  justify-content: space-between;
  align-items: center;
  margin-top: 28px;
  padding-top: 18px;
  border-top: 1px solid var(--glass-border);
}

.copyright {
  font-size: 0.8rem;
  color: var(--text-color);
  opacity: 0.5;
}

.support-links {
  display: flex;
  gap: 18px;
}

.support-link {
  font-size: 0.8rem;
  color: var(--text-color);
  opacity: 0.55;
  text-decoration: none;
  transition: opacity 0.25s ease;
}

.support-link:hover {
  opacity: 1;
  color: var(--accent);
}

@media (max-width: 480px) {
  .login-container { padding: 32px 22px; }
  .login-title { font-size: 1.8rem; }
}
</style>
