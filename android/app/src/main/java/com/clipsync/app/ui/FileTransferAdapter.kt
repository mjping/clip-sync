package com.clipsync.app.ui

import android.content.res.ColorStateList
import android.view.LayoutInflater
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
import java.util.Date
import java.util.Locale

class FileTransferAdapter(
    private val onClick: (FileTransferItem) -> Unit
) : ListAdapter<FileTransferItem, FileTransferAdapter.VH>(Diff) {

    private val timeFmt = SimpleDateFormat("HH:mm:ss", Locale.getDefault())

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
            tvFileMeta.text = "${FileTransferStore.formatSize(item.byteSize)} · ${item.senderName} · ${timeFmt.format(Date(item.timeMillis))}"

            val statusBg = ContextCompat.getColor(ctx, if (item.isError) R.color.rose_soft else R.color.canvas_bg)
            val statusFg = ContextCompat.getColor(ctx, if (item.isError) R.color.rose_text else R.color.slate_text)
            tvFileTransportStatus.text = "${item.transportLabel} · ${item.statusLabel}"
            tvFileTransportStatus.backgroundTintList = ColorStateList.valueOf(statusBg)
            tvFileTransportStatus.setTextColor(statusFg)

            root.setOnClickListener { onClick(item) }
        }
    }

    class VH(val binding: ItemFileTransferBinding) : RecyclerView.ViewHolder(binding.root)

    private object Diff : DiffUtil.ItemCallback<FileTransferItem>() {
        override fun areItemsTheSame(oldItem: FileTransferItem, newItem: FileTransferItem) = oldItem.eventId == newItem.eventId
        override fun areContentsTheSame(oldItem: FileTransferItem, newItem: FileTransferItem) = oldItem == newItem
    }
}
