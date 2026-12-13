package com.nexdesk.companion.data

import android.content.Context
import android.net.ConnectivityManager
import android.net.Network

/** Tracks the app's default network identity, including Wi-Fi to mobile transitions. */
internal class DefaultNetworkObserver(
    private val manager: ConnectivityManager,
    private val onChanged: (Boolean) -> Unit
) : ConnectivityManager.NetworkCallback() {
    private var current = manager.activeNetwork
    val initiallyAvailable = current != null

    fun register() = manager.registerDefaultNetworkCallback(this)
    fun unregister() = manager.unregisterNetworkCallback(this)

    override fun onAvailable(network: Network) {
        if (current == network) return
        current = network
        onChanged(true)
    }

    override fun onLost(network: Network) {
        if (current != network) return
        current = null
        onChanged(false)
    }

    companion object {
        fun create(context: Context, onChanged: (Boolean) -> Unit): DefaultNetworkObserver? =
            context.getSystemService(ConnectivityManager::class.java)?.let { DefaultNetworkObserver(it, onChanged) }
    }
}
