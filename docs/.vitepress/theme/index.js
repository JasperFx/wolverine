import DefaultTheme from 'vitepress/theme'
import './custom.css'
import CustomLayout from './CustomLayout.vue'
import AiSkillCallout from './AiSkillCallout.vue'

export default {
  extends: DefaultTheme,
  Layout: CustomLayout,
  enhanceApp({ app }) {
    // The "an AI skill covers this" callout on the error-reference and analyzer pages (GH-6186)
    app.component('AiSkillCallout', AiSkillCallout)
  }
}
