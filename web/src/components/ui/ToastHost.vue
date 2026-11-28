<script setup lang="ts">
import { ToastClose, ToastDescription, ToastPortal, ToastRoot, ToastTitle, ToastViewport, useToastManager } from 'reka-ui'
import UiIcon from './UiIcon.vue'

// 必须渲染在 ToastProvider 内：读取管理器中的提示队列，按到达顺序渲染。
const { toasts } = useToastManager()

function isError(toast: { data?: { tone?: string } }) {
  return toast.data?.tone === 'error'
}
</script>

<template>
  <ToastPortal>
    <ToastViewport class="toast-stack">
      <ToastRoot v-for="toast in toasts" :key="toast.id" :toast="toast" class="toast"
        :class="isError(toast) ? 'is-error' : 'is-success'">
        <UiIcon :name="isError(toast) ? 'alert' : 'check'" :size="16" />
        <div class="toast-copy">
          <ToastTitle as="strong" />
          <ToastDescription as="span" />
        </div>
        <ToastClose class="toast-dismiss" aria-label="关闭提示">
          <UiIcon name="x" :size="14" />
        </ToastClose>
      </ToastRoot>
    </ToastViewport>
  </ToastPortal>
</template>
