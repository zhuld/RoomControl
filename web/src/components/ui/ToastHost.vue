<script setup lang="ts">
import { dismissToast, toastQueue } from '../../lib/toast'
import UiIcon from './UiIcon.vue'

// 队列由 lib/toast.ts 持有，这里只负责渲染；关闭按钮与超时都走同一个 dismissToast。
</script>

<template>
  <Teleport to="body">
    <TransitionGroup tag="div" name="toast" class="toast-stack" role="region" aria-label="通知" aria-live="polite">
      <div v-for="toast in toastQueue" :key="toast.id" class="toast" role="status"
        :class="toast.tone === 'error' ? 'is-error' : 'is-success'">
        <UiIcon :name="toast.tone === 'error' ? 'alert' : 'check'" :size="16" />
        <div class="toast-copy">
          <strong>{{ toast.title }}</strong>
          <span>{{ toast.description }}</span>
        </div>
        <button type="button" class="toast-dismiss" aria-label="关闭提示" @click="dismissToast(toast.id)">
          <UiIcon name="x" :size="14" />
        </button>
      </div>
    </TransitionGroup>
  </Teleport>
</template>