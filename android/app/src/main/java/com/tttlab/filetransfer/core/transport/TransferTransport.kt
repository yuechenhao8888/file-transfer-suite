package com.tttlab.filetransfer.core.transport

import com.tttlab.filetransfer.core.storage.TransferPlan
import kotlinx.coroutines.flow.SharedFlow
import kotlinx.coroutines.flow.StateFlow

interface TransferTransport {
    val mode: TransferMode
    val state: StateFlow<TransportSnapshot>
    val events: SharedFlow<TransportEvent>

    suspend fun start()
    suspend fun stop()
    suspend fun sendFiles(plan: TransferPlan)
    suspend fun sendText(text: String)
    suspend fun cancelCurrentTransfer()
    suspend fun respondToPairConfirmation(requestId: String, accepted: Boolean)
}
