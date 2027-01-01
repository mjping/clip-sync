package com.clipsync.app.ui

import android.content.res.ColorStateList
import android.view.LayoutInflater
import android.view.View
import android.view.ViewGroup
import androidx.core.content.ContextCompat
import androidx.recyclerview.widget.DiffUtil
import androidx.recyclerview.widget.ListAdapter
import androidx.recyclerview.widget.RecyclerView
import com.clipsync.app.R
import com.clipsync.app.data.FileTransferItem
import com.clipsync.app.data.FileTransferStore
import com.clipsync.app.databinding.ItemFileTransferBinding
import java.text.SimpleDateFormat
import java.util.Calendar
import java.util.Date
import java.util.Locale

class FileTransferAdapter(
    private val onClick: (FileTransferItem) -> Unit,
    private val onCancel: (FileTransferItem) -> Unit,
    private val onDelete: (FileTransferItem) -> Unit
) : ListAdapter<FileTransferItem, FileTransferAdapter.VH>(Diff) {

    fun getItemAt(position: Int): FileTransferItem? =
        if (position in 0 until itemCount) getItem(position) else null

    private val timeFmt = SimpleDateFormat("HH:mm:ss", Locale.getDefault())
    private val dateTimeFmt = SimpleDateFormat("MM-dd HH:mm", Locale.getDefault())

    override fun onCreateViewHolder(parent: ViewGroup, viewType: Int): VH {
        val binding = ItemFileTransferBinding.inflate(LayoutInflater.from(parent.context), parent, false)
        return VH(binding)
    }

    override fun onBindViewHolder(holder: VH, position: Int) {
        val item = getItem(position)
        val ctx = holder.itemView.context
        holder.binding.apply {
            val tileBg = ContextCompat.getColor(ctx, if (item.isIncoming) R.color.blue_soft else R.color.accent_emerald_soft)
            val tileFg = ContextCompat.getColor(ctx, if (item.isIncoming) R.color.blue_text else R.color.accent_emerald_text)
            flExtTile.backgroundTintList = ColorStateList.valueOf(tileBg)
            tvExtBadge.text = FileTransferStore.extensionBadge(item.fileName)
            tvExtBadge.setTextColor(tileFg)

            tvFileDirection.text = if (item.isIncoming) "收" else "发"
            tvFileDirection.backgroundTintList = ColorStateList.valueOf(tileBg)
            tvFileDirection.setTextColor(tileFg)

            tvFileName.text = item.fileName
            tvFileMeta.text = if (item.isInProgress) {
                val base = "${FileTransferStore.formatSize(item.transferredBytes)} / ${FileTransferStore.formatSize(item.byteSize)}"
                if (item.speedLabel.isNotBlank()) "$base · ${item.speedLabel}" else "$base (${item.progressPercent}%)"
            } else {
                "${FileTransferStore.formatSize(item.byteSize)} · ${item.senderName} · ${formatTimeLabel(item.timeMillis)}"
            }

            val (statusBgRes, statusFgRes) = when {
                item.isError -> R.color.rose_soft to R.color.rose_text
                item.transportLabel == "局域网" -> R.color.accent_emerald_soft to R.color.accent_emerald_text
                item.transportLabel == "P2P 直连" -> R.color.blue_soft to R.color.blue_text
                item.transportLabel == "P2P 探测" -> R.color.violet_soft to R.color.violet_text
                else -> R.color.canvas_bg to R.color.slate_text
            }
            val statusBg = ContextCompat.getColor(ctx, statusBgRes)
            val statusFg = ContextCompat.getColor(ctx, statusFgRes)
            tvFileTransportStatus.text = "${item.transportLabel} · ${item.statusLabel}"
            tvFileTransportStatus.backgroundTintList = ColorStateList.valueOf(statusBg)
            tvFileTransportStatus.setTextColor(statusFg)

            if (item.isInProgress) {
                pbFileProgress.visibility = View.VISIBLE
                pbFileProgress.progress = item.progressPercent
                val barColor = ContextCompat.getColor(ctx, if (item.isIncoming) R.color.blue_text else R.color.accent_emerald)
                pbFileProgress.progressTintList = ColorStateList.valueOf(barColor)
                btnCancelTransfer.visibility = View.VISIBLE
                btnCancelTransfer.setOnClickListener { onCancel(item) }
                btnDeleteTransfer.visibility = View.GONE
                btnDeleteTransfer.setOnClickListener(null)
            } else {
                pbFileProgress.visibility = View.GONE
                btnCancelTransfer.visibility = View.GONE
                btnCancelTransfer.setOnClickListener(null)
                btnDeleteTransfer.visibility = View.VISIBLE
                btnDeleteTransfer.setOnClickListener { onDelete(item) }
            }

            root.setOnClickListener {
                if (item.canOpenFile) onClick(item)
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

    class VH(val binding: ItemFileTransferBinding) : RecyclerView.ViewHolder(binding.root)

    private object Diff : DiffUtil.ItemCallback<FileTransferItem>() {
        override fun areItemsTheSame(oldItem: FileTransferItem, newItem: FileTransferItem) = oldItem.eventId == newItem.eventId
        override fun areContentsTheSame(oldItem: FileTransferItem, newItem: FileTransferItem) = oldItem == newItem
    }
}
