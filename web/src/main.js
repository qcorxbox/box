import { createApp } from 'vue'
import './style.css'
import App from './App.vue'
import router from './router'

const app = createApp(App)
app.use(router)

// 图标库：FontAwesome（WinUI 风格图标）
import { library } from '@fortawesome/fontawesome-svg-core'
import { FontAwesomeIcon } from '@fortawesome/vue-fontawesome'
import {
  faHome, faUser, faGlobe, faGamepad, faPaintbrush, faPuzzlePiece,
  faCartShopping, faArrowsRotate, faGear, faWrench, faFileLines,
  faMoon, faSun, faCircle, faMinus, faXmark, faMask, faCircleCheck
} from '@fortawesome/free-solid-svg-icons'
library.add(
  faHome, faUser, faGlobe, faGamepad, faPaintbrush, faPuzzlePiece,
  faCartShopping, faArrowsRotate, faGear, faWrench, faFileLines,
  faMoon, faSun, faCircle, faMinus, faXmark, faMask, faCircleCheck
)
app.component('font-awesome-icon', FontAwesomeIcon)

// 通用组件
import Alert from './components/Alert.vue'
app.component('Alert', Alert)
import Loading from './components/Loading.vue'
app.component('Loading', Loading)
app.mount('#app')
