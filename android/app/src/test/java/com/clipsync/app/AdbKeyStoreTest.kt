package com.clipsync.app

import com.clipsync.app.clipboard.AdbKeyStore
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder
import java.io.File
import java.security.Signature

class AdbKeyStoreTest {

    @get:Rule
    val tempFolder = TemporaryFolder()

    @Test
    fun generatesValidSelfSignedX509CertificateAndMatchingKey() {
        val identity = AdbKeyStore.generateSelfSignedIdentity(commonName = "ClipSync")
        val cert = identity.certificate

        cert.checkValidity()
        cert.verify(cert.publicKey)
        assertEquals(3, cert.version)
        assertTrue(cert.subjectX500Principal.name.contains("CN=ClipSync"))
        assertEquals(cert.subjectX500Principal, cert.issuerX500Principal)

        // Verify the private key matches the certificate's public key
        val sample = "clipsync-adb-tls-check".toByteArray(Charsets.UTF_8)
        val signer = Signature.getInstance("SHA256withRSA")
        signer.initSign(identity.privateKey)
        signer.update(sample)
        val sig = signer.sign()

        val verifier = Signature.getInstance("SHA256withRSA")
        verifier.initVerify(cert.publicKey)
        verifier.update(sample)
        assertTrue(verifier.verify(sig))
    }

    @Test
    fun persistsAndReloadsSameIdentityAcrossStoreInstances() {
        val dir = File(tempFolder.root, "adb_identity")
        val firstStore = AdbKeyStore(dir)
        val created = firstStore.getOrCreate()

        val secondStore = AdbKeyStore(dir)
        val reloaded = secondStore.getOrCreate()

        assertArrayEquals(created.privateKey.encoded, reloaded.privateKey.encoded)
        assertArrayEquals(created.certificate.encoded, reloaded.certificate.encoded)
        reloaded.certificate.verify(reloaded.certificate.publicKey)
    }
}
