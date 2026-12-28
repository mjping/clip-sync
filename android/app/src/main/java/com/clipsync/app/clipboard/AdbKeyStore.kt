package com.clipsync.app.clipboard

import java.io.ByteArrayInputStream
import java.io.ByteArrayOutputStream
import java.io.File
import java.math.BigInteger
import java.security.KeyFactory
import java.security.KeyPair
import java.security.KeyPairGenerator
import java.security.PrivateKey
import java.security.SecureRandom
import java.security.Signature
import java.security.cert.CertificateFactory
import java.security.cert.X509Certificate
import java.security.spec.PKCS8EncodedKeySpec
import java.text.SimpleDateFormat
import java.util.Calendar
import java.util.Date
import java.util.Locale
import java.util.TimeZone

data class AdbIdentity(
    val privateKey: PrivateKey,
    val certificate: X509Certificate
)

/**
 * Generates and persists ClipSync's RSA-2048 private key and self-signed X.509v3 certificate
 * for Android 11+ Wireless Debugging (ADB TLSv1.3 + SPAKE2 pairing).
 * Uses pure JDK crypto + RFC 5280 DER encoding with zero extra third-party dependencies.
 */
class AdbKeyStore(private val storageDir: File) {

    companion object {
        private const val PRIVATE_KEY_FILE = "adb_private.pk8"
        private const val CERTIFICATE_FILE = "adb_cert.der"

        // OID 1.2.840.113549.1.1.11 (sha256WithRSAEncryption)
        private val OID_SHA256_WITH_RSA = byteArrayOf(
            0x2A, 0x86.toByte(), 0x48, 0x86.toByte(), 0xF7.toByte(), 0x0D, 0x01, 0x01, 0x0B
        )

        // OID 2.5.4.3 (commonName / CN)
        private val OID_COMMON_NAME = byteArrayOf(0x55, 0x04, 0x03)

        internal fun generateSelfSignedIdentity(
            commonName: String = "ClipSync",
            nowMillis: Long = System.currentTimeMillis()
        ): AdbIdentity {
            val kpg = KeyPairGenerator.getInstance("RSA")
            kpg.initialize(2048, SecureRandom())
            val keyPair = kpg.generateKeyPair()
            val certDer = buildSelfSignedX509Der(keyPair, commonName, nowMillis)
            val cert = CertificateFactory.getInstance("X.509")
                .generateCertificate(ByteArrayInputStream(certDer)) as X509Certificate
            return AdbIdentity(keyPair.private, cert)
        }

        private fun buildSelfSignedX509Der(
            keyPair: KeyPair,
            commonName: String,
            nowMillis: Long
        ): ByteArray {
            val serialBytes = ByteArray(8).also { SecureRandom().nextBytes(it) }
            val serial = BigInteger(1, serialBytes).let { if (it == BigInteger.ZERO) BigInteger.ONE else it }

            val sigAlg = derSequence(derOid(OID_SHA256_WITH_RSA), derNull())
            val name = derSequence(
                derSet(
                    derSequence(
                        derOid(OID_COMMON_NAME),
                        derUtf8String(commonName)
                    )
                )
            )

            val notBefore = Date(nowMillis - 24L * 3_600_000L)
            val notAfterCal = Calendar.getInstance(TimeZone.getTimeZone("UTC")).apply {
                timeInMillis = nowMillis
                add(Calendar.YEAR, 25)
            }
            val validity = derSequence(derTime(notBefore), derTime(notAfterCal.time))

            // version [0] EXPLICIT INTEGER v3 (2)
            val versionV3 = derTagged(0xA0, derInteger(BigInteger.valueOf(2)))
            val spki = keyPair.public.encoded

            val tbsCertificate = derSequence(
                versionV3,
                derInteger(serial),
                sigAlg,
                name,
                validity,
                name,
                spki
            )

            val signer = Signature.getInstance("SHA256withRSA")
            signer.initSign(keyPair.private)
            signer.update(tbsCertificate)
            val signatureBytes = signer.sign()

            return derSequence(
                tbsCertificate,
                sigAlg,
                derBitString(signatureBytes)
            )
        }

        private fun derTime(date: Date): ByteArray {
            val cal = Calendar.getInstance(TimeZone.getTimeZone("UTC")).apply { time = date }
            val year = cal.get(Calendar.YEAR)
            return if (year in 1950..2049) {
                val fmt = SimpleDateFormat("yyMMddHHmmss'Z'", Locale.US).apply {
                    timeZone = TimeZone.getTimeZone("UTC")
                }
                derElement(0x17, fmt.format(date).toByteArray(Charsets.US_ASCII))
            } else {
                val fmt = SimpleDateFormat("yyyyMMddHHmmss'Z'", Locale.US).apply {
                    timeZone = TimeZone.getTimeZone("UTC")
                }
                derElement(0x18, fmt.format(date).toByteArray(Charsets.US_ASCII))
            }
        }

        private fun derSequence(vararg items: ByteArray): ByteArray = derElement(0x30, concat(*items))
        private fun derSet(vararg items: ByteArray): ByteArray = derElement(0x31, concat(*items))
        private fun derTagged(tag: Int, content: ByteArray): ByteArray = derElement(tag, content)
        private fun derInteger(value: BigInteger): ByteArray = derElement(0x02, value.toByteArray())
        private fun derOid(encodedOid: ByteArray): ByteArray = derElement(0x06, encodedOid)
        private fun derNull(): ByteArray = byteArrayOf(0x05, 0x00)
        private fun derUtf8String(text: String): ByteArray = derElement(0x0C, text.toByteArray(Charsets.UTF_8))

        private fun derBitString(bytes: ByteArray): ByteArray {
            val payload = ByteArray(bytes.size + 1)
            payload[0] = 0x00
            System.arraycopy(bytes, 0, payload, 1, bytes.size)
            return derElement(0x03, payload)
        }

        private fun derElement(tag: Int, content: ByteArray): ByteArray {
            val out = ByteArrayOutputStream(content.size + 6)
            out.write(tag)
            val len = content.size
            when {
                len < 0x80 -> out.write(len)
                len <= 0xFF -> {
                    out.write(0x81)
                    out.write(len)
                }
                len <= 0xFFFF -> {
                    out.write(0x82)
                    out.write((len shr 8) and 0xFF)
                    out.write(len and 0xFF)
                }
                else -> {
                    out.write(0x83)
                    out.write((len shr 16) and 0xFF)
                    out.write((len shr 8) and 0xFF)
                    out.write(len and 0xFF)
                }
            }
            out.write(content)
            return out.toByteArray()
        }

        private fun concat(vararg parts: ByteArray): ByteArray {
            val total = parts.sumOf { it.size }
            val out = ByteArray(total)
            var pos = 0
            for (p in parts) {
                System.arraycopy(p, 0, out, pos, p.size)
                pos += p.size
            }
            return out
        }
    }

    private val gate = Any()
    @Volatile
    private var cached: AdbIdentity? = null

    fun getOrCreate(): AdbIdentity {
        cached?.let { return it }
        synchronized(gate) {
            cached?.let { return it }
            loadExisting()?.let {
                cached = it
                return it
            }
            val created = generateSelfSignedIdentity()
            persist(created)
            cached = created
            return created
        }
    }

    private fun loadExisting(): AdbIdentity? {
        val keyFile = File(storageDir, PRIVATE_KEY_FILE)
        val certFile = File(storageDir, CERTIFICATE_FILE)
        if (!keyFile.exists() || !certFile.exists()) return null
        return runCatching {
            val keyBytes = keyFile.readBytes()
            val certBytes = certFile.readBytes()
            val privateKey = KeyFactory.getInstance("RSA").generatePrivate(PKCS8EncodedKeySpec(keyBytes))
            val cert = CertificateFactory.getInstance("X.509")
                .generateCertificate(ByteArrayInputStream(certBytes)) as X509Certificate
            cert.checkValidity()
            AdbIdentity(privateKey, cert)
        }.getOrNull()
    }

    private fun persist(identity: AdbIdentity) {
        storageDir.mkdirs()
        val keyFile = File(storageDir, PRIVATE_KEY_FILE)
        val certFile = File(storageDir, CERTIFICATE_FILE)
        keyFile.writeBytes(identity.privateKey.encoded)
        certFile.writeBytes(identity.certificate.encoded)
        runCatching { keyFile.setReadable(false, false); keyFile.setReadable(true, true) }
        runCatching { certFile.setReadable(false, false); certFile.setReadable(true, true) }
    }
}
