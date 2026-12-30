package com.clipsync.app.ui

import android.content.res.ColorStateList
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.util.LruCache
import android.view.LayoutInflater
import android.view.View
import android.view.ViewGroup
import androidx.core.content.ContextCompat
import androidx.recyclerview.widget.DiffUtil
import androidx.recyclerview.widget.ListAdapter
import androidx.recyclerview.widget.RecyclerView
import com.clipsync.app.R
import com.clipsync.app.data.FileTransferStore
import com.clipsync.app.data.SyncHistoryItem
import com.clipsync.app.databinding.ItemHistoryBinding
import com.clipsync.app.protocol.ProtocolConstants
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancelChildren
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import java.io.File
import java.text.SimpleDateFormat
import java.util.Calendar
import java.util.Date
import java.util.Locale

class HistoryAdapter(
    private val onClick: (SyncHistoryItem) -> Unit,
    private val onPinClick: (SyncHistoryItem) -> Unit,
    private val onLongClick: (SyncHistoryItem) -> Unit = {},
    private val thumbnailScope: CoroutineScope? = null
) : ListAdapter<SyncHistoryItem, HistoryAdapter.VH>(Diff) {

    fun getItemAt(position: Int): SyncHistoryItem? =
        if (position in 0 until itemCount) getItem(position) else null

    private val timeFmt = SimpleDateFormat("HH:mm:ss", Locale.getDefault())
    private val dateTimeFmt = SimpleDateFormat("MM-dd HH:mm", Locale.getDefault())
    private val thumbCache = LruCache<String, Bitmap>(32)
    private val fallbackJob = SupervisorJob()
    private val effectiveScope: CoroutineScope =
        thumbnailScope ?: CoroutineScope(fallbackJob + Dispatchers.Main.immediate)

    override fun onCreateViewHolder(parent: ViewGroup, viewType: Int): VH {
        val binding = ItemHistoryBinding.inflate(LayoutInflater.from(parent.context), parent, false)
        return VH(binding)
    }

    override fun onBindViewHolder(holder: VH, position: Int) {
        val item = getItem(position)
        val ctx = holder.itemView.context
        holder.binding.apply {
            tvPinned.visibility = if (item.isPinned) View.VISIBLE else View.GONE
            root.strokeColor = ContextCompat.getColor(
                ctx,
                if (item.isPinned) R.color.accent_emerald else R.color.border_subtle
            )

            val dirBg = ContextCompat.getColor(ctx, if (item.isIncoming) R.color.blue_soft else R.color.accent_emerald_soft)
            val dirFg = ContextCompat.getColor(ctx, if (item.isIncoming) R.color.blue_text else R.color.accent_emerald_text)
            tvDirection.text = if (item.isIncoming) "收" else "发"
            tvDirection.backgroundTintList = ColorStateList.valueOf(dirBg)
            tvDirection.setTextColor(dirFg)

            val isImage = item.kind == ProtocolConstants.KIND_IMAGE
            val (kindText, kindBgRes, kindFgRes) = when {
                isImage -> Triple("图片", R.color.violet_soft, R.color.violet_text)
                item.hasRtf -> Triple("富文本", R.color.blue_soft, R.color.blue_text)
                item.hasHtml -> Triple("HTML", R.color.blue_soft, R.color.blue_text)
                else -> Triple("文本", R.color.slate_soft, R.color.slate_text)
            }
            tvKind.text = kindText
            tvKind.backgroundTintList = ColorStateList.valueOf(ContextCompat.getColor(ctx, kindBgRes))
            tvKind.setTextColor(ContextCompat.getColor(ctx, kindFgRes))

            btnPin.visibility = if (item.canPin) View.VISIBLE else View.GONE
            btnPin.imageTintList = ColorStateList.valueOf(
                ContextCompat.getColor(ctx, if (item.isPinned) R.color.accent_emerald else R.color.text_muted)
            )
            btnPin.setOnClickListener { onPinClick(item) }

            tvSenderTime.text = "${item.senderName} · ${formatTimeLabel(item.timeMillis)}"

            val (statusBgRes, statusFgRes) = when {
                item.isPendingBackfill -> R.color.amber_soft to R.color.amber_text
                item.isError -> R.color.rose_soft to R.color.rose_text
                else -> R.color.canvas_bg to R.color.slate_text
            }
            val badgeText = when {
                item.isPendingBackfill -> "待补发"
                item.isError -> if (item.statusLabel == "失败") "失败" else "未同步"
                item.statusLabel == "发送中" || item.statusLabel == "发送中..." -> "发送中"
                else -> item.transportLabel.ifBlank { "已同步" }
            }
            val statusBg = ContextCompat.getColor(ctx, statusBgRes)
            val statusFg = ContextCompat.getColor(ctx, statusFgRes)
            tvTransportStatus.text = badgeText
            tvTransportStatus.backgroundTintList = ColorStateList.valueOf(statusBg)
            tvTransportStatus.setTextColor(statusFg)

            holder.thumbJob?.cancel()
            holder.thumbJob = null

            val imagePath = if (isImage) item.imageFilePath?.takeIf { it.isNotBlank() } else null
            holder.boundImagePath = imagePath
            val cachedBmp = imagePath?.let { thumbCache.get(it) }
            if (cachedBmp != null) {
                tvPreview.visibility = View.GONE
                layoutImagePreview.visibility = View.VISIBLE
                ivImagePreview.setImageBitmap(cachedBmp)
                tvImageSize.text = FileTransferStore.formatSize(item.byteSize.toLong())
            } else {
                layoutImagePreview.visibility = View.GONE
                ivImagePreview.setImageDrawable(null)
                tvPreview.visibility = View.VISIBLE
                tvPreview.text = item.previewText

                if (imagePath != null) {
                    val expectedPath = imagePath
                    val byteSize = item.byteSize.toLong()
                    holder.thumbJob = effectiveScope.launch {
                        val decoded = withContext(Dispatchers.IO) { decodeThumbnail(expectedPath) }
                        if (holder.boundImagePath != expectedPath) return@launch
                        if (decoded != null) {
                            tvPreview.visibility = View.GONE
                            layoutImagePreview.visibility = View.VISIBLE
                            ivImagePreview.setImageBitmap(decoded)
                            tvImageSize.text = FileTransferStore.formatSize(byteSize)
                        }
                    }
                }
            }

            root.setOnClickListener { onClick(item) }
            root.setOnLongClickListener {
                onLongClick(item)
                true
            }
        }
    }

    private fun formatTimeLabel(timeMillis: Long): String {
        val now = Calendar.getInstance()
        val target = Calendar.getInstance().apply { timeInMillis = timeMillis }
        val sameDay = now.get(Calendar.YEAR) == target.get(Calendar.YEAR) &&
            now.get(Calendar.DAY_OF_YEAR) == target.get(Calendar.DAY_OF_YEAR)
        return if (sameDay) timeFmt.format(Date(timeMillis)) else dateTimeFmt.format(Date(timeMillis))
    }

    override fun onViewRecycled(holder: VH) {
        holder.thumbJob?.cancel()
        holder.thumbJob = null
        holder.boundImagePath = null
        super.onViewRecycled(holder)
    }

    override fun onDetachedFromRecyclerView(recyclerView: RecyclerView) {
        if (thumbnailScope == null) {
            fallbackJob.cancelChildren()
        }
        super.onDetachedFromRecyclerView(recyclerView)
    }

    private fun decodeThumbnail(path: String): Bitmap? {
        thumbCache.get(path)?.let { return it }
        val file = File(path)
        if (!file.exists()) return null

        return runCatching {
            val bounds = BitmapFactory.Options().apply { inJustDecodeBounds = true }
            BitmapFactory.decodeFile(path, bounds)
            val maxSide = maxOf(bounds.outWidth, bounds.outHeight)
            if (maxSide <= 0) return null
            var sample = 1
            while (maxSide / sample > 480) {
                sample *= 2
            }
            val opts = BitmapFactory.Options().apply { inSampleSize = sample }
            BitmapFactory.decodeFile(path, opts)?.also { bmp ->
                thumbCache.put(path, bmp)
            }
        }.getOrNull()
    }

    class VH(val binding: ItemHistoryBinding) : RecyclerView.ViewHolder(binding.root) {
        var boundImagePath: String? = null
        var thumbJob: Job? = null
    }

    private object Diff : DiffUtil.ItemCallback<SyncHistoryItem>() {
        override fun areItemsTheSame(oldItem: SyncHistoryItem, newItem: SyncHistoryItem) = oldItem.eventId == newItem.eventId
        override fun areContentsTheSame(oldItem: SyncHistoryItem, newItem: SyncHistoryItem) = oldItem == newItem
    }
}
