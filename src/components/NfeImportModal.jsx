import { lazy, Suspense, useRef, useState } from 'react'
import jsQR from 'jsqr'
import { api } from '../services/api.js'

const BarcodeScannerModal = lazy(() => import('./BarcodeScannerModal.jsx'))

async function inspectReceiptImage(image) {
  const maxDimension = 2400
  const scale = Math.min(1, maxDimension / Math.max(image.naturalWidth, image.naturalHeight))
  const width = Math.max(1, Math.round(image.naturalWidth * scale))
  const height = Math.max(1, Math.round(image.naturalHeight * scale))
  const canvas = document.createElement('canvas')
  canvas.width = width
  canvas.height = height

  const context = canvas.getContext('2d', { willReadFrequently: true })
  if (!context) throw new Error('Não foi possível preparar a imagem para leitura.')

  if (typeof globalThis.BarcodeDetector === 'function') {
    try {
      const detector = new globalThis.BarcodeDetector({ formats: ['qr_code'] })
      const [barcode] = await detector.detect(image)
      if (barcode?.rawValue) {
        context.drawImage(image, 0, 0, width, height)
        return { qrContent: barcode.rawValue.trim(), canvas }
      }
    } catch {
      // Alguns navegadores expõem BarcodeDetector, mas não implementam QR Code.
    }
  }

  context.drawImage(image, 0, 0, width, height)
  let imageData = context.getImageData(0, 0, width, height)
  let qrCode = jsQR(imageData.data, width, height, { inversionAttempts: 'attemptBoth' })

  if (!qrCode) {
    context.filter = 'grayscale(1) contrast(1.6)'
    context.drawImage(image, 0, 0, width, height)
    context.filter = 'none'
    imageData = context.getImageData(0, 0, width, height)
    qrCode = jsQR(imageData.data, width, height, { inversionAttempts: 'attemptBoth' })
  }

  return { qrContent: qrCode?.data?.trim() || '', canvas }
}

export default function NfeImportModal({
  categories = [],
  onClose,
  onImportSuccess,
}) {
  const [loading, setLoading] = useState(false)
  const [loadingProgress, setLoadingProgress] = useState('')
  const [error, setError] = useState('')
  const [portalUrl, setPortalUrl] = useState('')
  const [accessKeyInput, setAccessKeyInput] = useState('')
  const [qrLookupUrl, setQrLookupUrl] = useState('')
  const [scannerOpen, setScannerOpen] = useState(false)

  // Dados extraídos e prontos para conferência
  const [parsedData, setParsedData] = useState(null)
  const [storeName, setStoreName] = useState('')
  const [notes, setNotes] = useState('')
  const [items, setItems] = useState([])
  const [hasPriceEdits, setHasPriceEdits] = useState(false)

  const fileInputRef = useRef(null)
  const xmlInputRef = useRef(null)

  function handleAccessKeyChange(value) {
    const input = value.trim()
    if (/^https?:\/\//i.test(input)) {
      setQrLookupUrl(input)
      setAccessKeyInput(input.match(/(?<!\d)\d{44}(?!\d)/)?.[0] || '')
    } else {
      setQrLookupUrl('')
      setAccessKeyInput(input.replace(/\D/g, '').slice(0, 44))
    }
    setError('')
    setPortalUrl('')
  }

  function friendlyImportError(err, fallback) {
    if (err?.status === 504) return 'A consulta demorou mais que o esperado. Tente novamente ou use o XML da nota.'
    if (err?.status === 502) return 'O portal da SEFAZ está indisponível no momento. Tente novamente mais tarde.'
    if (err?.status >= 500) return 'Não conseguimos consultar a nota agora. Tente novamente em alguns instantes.'
    return err?.message || fallback
  }

  function handleParsedResponse(data, sourceLabel, fallback) {
    if (data?.requiresUserAction || !Array.isArray(data?.items) || data.items.length === 0) {
      setPortalUrl(data?.portalUrl || data?.url || '')
      setError(data?.userMessage || fallback)
      return false
    }

    setPortalUrl('')
    setError('')
    populateParsedData(data, sourceLabel)
    return true
  }

  async function handleAccessKeySubmit() {
    if (qrLookupUrl) {
      await handleUrlSubmit(qrLookupUrl)
      return
    }

    if (accessKeyInput.length !== 44) {
      setError(`A chave de acesso precisa ter 44 números. Você informou ${accessKeyInput.length}.`)
      return
    }

    setError('')
    setLoading(true)
    setLoadingProgress('Validando a chave e identificando o portal da SEFAZ...')
    try {
      const result = await api.parseNfeKey(accessKeyInput)
      handleParsedResponse(result, 'Chave de acesso', 'Não encontramos produtos nesta consulta. Use o QR Code, uma foto ou o XML da nota.')
    } catch (err) {
      setPortalUrl(err.data?.portalUrl || '')
      setError(friendlyImportError(err, 'Não conseguimos validar essa chave. Confira os 44 números impressos no cupom.'))
    } finally {
      setLoading(false)
      setLoadingProgress('')
    }
  }

  async function handlePasteAccessKey() {
    try {
      const clipboardText = await navigator.clipboard.readText()
      if (!clipboardText.trim()) {
        setError('A área de transferência está vazia. Copie a chave e tente novamente.')
        return
      }
      handleAccessKeyChange(clipboardText)
    } catch {
      setError('Não foi possível acessar a área de transferência. Cole a chave diretamente no campo.')
    }
  }

  function handleQrScan(value) {
    setScannerOpen(false)
    const scannedValue = String(value || '').trim()
    if (/^https?:\/\//i.test(scannedValue)) {
      void handleUrlSubmit(scannedValue)
      return
    }

    const key = scannedValue.replace(/\D/g, '')
    handleAccessKeyChange(key)
    if (key.length === 44) {
      setLoading(true)
      setLoadingProgress('Validando a chave da nota...')
      void api.parseNfeKey(key)
        .then((result) => handleParsedResponse(result, 'QR Code da nota', 'Não encontramos produtos nesta consulta.'))
        .catch((err) => setError(friendlyImportError(err, 'Esse QR Code não parece ser de uma nota fiscal válida.')))
        .finally(() => {
          setLoading(false)
          setLoadingProgress('')
        })
      return
    }
    setError('Esse QR Code não contém um link ou uma chave de nota reconhecida. Tente fotografar o cupom ou importar o XML.')
  }

  // 1. Processar Foto / Print (Dual: QR Code Detector + OCR)
  async function handleImageFile(file) {
    if (!file) return
    setError('')
    setLoading(true)
    setLoadingProgress('Carregando imagem do cupom...')
    let imageUrl = ''
    let qrLookupMessage = ''

    try {
      imageUrl = URL.createObjectURL(file)
      const img = new Image()

      await new Promise((resolve, reject) => {
        img.onload = resolve
        img.onerror = () => reject(new Error('Não foi possível carregar a imagem selecionada.'))
        img.src = imageUrl
      })

      // PASSO 1: tentar o detector nativo e depois o jsQR com imagem em maior resolução.
      setLoadingProgress('Procurando QR Code da SEFAZ na foto...')
      const { qrContent, canvas } = await inspectReceiptImage(img)

      if (/^https?:\/\//i.test(qrContent)) {
        setLoadingProgress('⚡ QR Code identificado! Consultando dados oficiais da SEFAZ...')
        try {
          const sefazResult = await api.parseNfeUrl(qrContent)
          if (handleParsedResponse(sefazResult, 'QR Code da SEFAZ', 'A página não trouxe os produtos.')) {
            setLoading(false)
            return
          }
          qrLookupMessage = sefazResult.userMessage || 'O QR Code foi lido, mas a SEFAZ não liberou os produtos automaticamente.'
        } catch {
          qrLookupMessage = 'O QR Code foi lido, mas o portal da SEFAZ não retornou os dados da nota.'
        }
      }

      // PASSO 2: Se não achou QR Code ou a SEFAZ falhou, executar OCR no texto impresso
      setLoadingProgress('Lendo texto do cupom fiscal com OCR (aguarde alguns instantes)...')
      const { createWorker } = await import('tesseract.js')
      const worker = await createWorker('por')
      let ocrResult
      try {
        ocrResult = await worker.recognize(canvas)
      } finally {
        await worker.terminate()
      }

      const text = ocrResult?.data?.text || ''
      if (!text.trim()) {
        throw new Error('Não foi possível reconhecer o texto na foto. Certifique-se de que a foto está nítida e bem iluminada.')
      }

      setLoadingProgress('Estruturando itens e valores do cupom...')
      const textResult = await api.parseNfeText(text)
      handleParsedResponse(textResult, 'Foto / OCR', 'Não identificamos produtos na foto. Tente outra imagem mais nítida ou importe o XML.')
    } catch (err) {
      const processingError = friendlyImportError(err, 'Não foi possível processar a imagem. Confira se o cupom está nítido e tente novamente.')
      setError([qrLookupMessage, processingError].filter(Boolean).join(' '))
    } finally {
      if (imageUrl) URL.revokeObjectURL(imageUrl)
      setLoading(false)
      setLoadingProgress('')
    }
  }

  // 2. Processar URL do QR Code
  async function handleUrlSubmit(url) {
    if (!url || !url.trim()) {
      setError('Informe o link do QR Code da NFC-e.')
      return
    }

    setError('')
    setLoading(true)
    setLoadingProgress('Consultando portal oficial da SEFAZ...')

    try {
      const result = await api.parseNfeUrl(url.trim())
      handleParsedResponse(result, 'Link SEFAZ', 'Não encontramos produtos nessa página. Tente usar o XML ou uma foto do cupom.')
    } catch (err) {
      setError(friendlyImportError(err, 'Não conseguimos ler essa nota. Confira o QR Code ou tente uma foto do cupom.'))
    } finally {
      setLoading(false)
      setLoadingProgress('')
    }
  }

  // 3. Processar Arquivo XML
  async function handleXmlFile(file) {
    if (!file) return
    setError('')
    setLoading(true)
    setLoadingProgress('Lendo arquivo XML da NF-e...')

    try {
      const xmlText = await file.text()
      const result = await api.parseNfeXml(xmlText)
      handleParsedResponse(result, 'Arquivo XML', 'O XML não contém uma lista de produtos reconhecível. Confira se selecionou a nota completa.')
    } catch (err) {
      setError(friendlyImportError(err, 'Não foi possível ler o arquivo XML. Confira se selecionou o arquivo correto.'))
    } finally {
      setLoading(false)
      setLoadingProgress('')
    }
  }

  // Popula os dados na tabela de conferência
  function populateParsedData(data, sourceLabel) {
    setParsedData({
      ...data,
      sourceLabel,
    })
    setStoreName(data.storeName || 'Supermercado')
    setNotes(
      data.invoiceNumber
        ? `Nota Fiscal #${data.invoiceNumber} (${sourceLabel})`
        : `Cupom Fiscal importado via ${sourceLabel}`
    )

    // Formatar itens para edição
    const formattedItems = (data.items || []).map((it, idx) => ({
      id: `parsed-${idx}-${Date.now()}`,
      productId: it.productId || null,
      name: it.name,
      barcode: it.barcode || it.code || '',
      quantity: Number(it.quantity) || 1,
      unit: it.unit || 'un',
      unitPrice: Number(it.unitPrice) || 0,
      previousUnitPrice: Number(it.previousUnitPrice) || Number(it.unitPrice) || 0,
      totalPrice: Number(it.totalPrice) || Number(it.quantity) * Number(it.unitPrice),
      categoryId: it.categoryId || categories[0]?.id || null,
      categoryName: it.categoryName || categories[0]?.name || 'Alimentos',
      categoryColor: it.categoryColor || '#3b82f6',
      isExisting: it.isExisting || false,
      currentStock: it.currentStock || 0,
    }))

    setItems(formattedItems)
    setHasPriceEdits(false)
  }

  // Ações na tabela de itens
  function handleUpdateItem(id, field, value) {
    if (field === 'quantity' || field === 'unitPrice') setHasPriceEdits(true)
    setItems((prev) =>
      prev.map((it) => {
        if (it.id !== id) return it
        const updated = { ...it, [field]: value }

        if (field === 'quantity' || field === 'unitPrice') {
          const q = Number(field === 'quantity' ? value : updated.quantity) || 0
          const p = Number(field === 'unitPrice' ? value : updated.unitPrice) || 0
          updated.totalPrice = Number((q * p).toFixed(2))
        }

        if (field === 'categoryId') {
          const cat = categories.find((c) => c.id === Number(value))
          if (cat) {
            updated.categoryName = cat.name
            updated.categoryColor = cat.color
          }
        }

        return updated
      })
    )
  }

  function handleRemoveItem(id) {
    setHasPriceEdits(true)
    setItems((prev) => prev.filter((it) => it.id !== id))
  }

  function handleAddNewItem() {
    setHasPriceEdits(true)
    setItems((prev) => [
      ...prev,
      {
        id: `parsed-manual-${Date.now()}`,
        productId: null,
        name: 'Novo Item',
        barcode: '',
        quantity: 1,
        unit: 'un',
        unitPrice: 0,
        previousUnitPrice: 0,
        totalPrice: 0,
        categoryId: categories[0]?.id || null,
        categoryName: categories[0]?.name || 'Geral',
        categoryColor: categories[0]?.color || '#3b82f6',
        isExisting: false,
        currentStock: 0,
      },
    ])
  }

  // Totalizador da nota
  const computedTotal = items.reduce((acc, it) => acc + (Number(it.totalPrice) || 0), 0)
  const computedUnits = items.reduce((acc, it) => acc + (Number(it.quantity) || 0), 0)
  const invoiceTotal = Number(parsedData?.totalAmount) || 0
  const purchaseTotal = invoiceTotal > 0 && !hasPriceEdits ? invoiceTotal : computedTotal

  // Finalizar e enviar para o estoque (chama atomicamente POST /api/purchases)
  async function handleConfirmImport() {
    if (items.length === 0) {
      setError('A lista de itens está vazia.')
      return
    }

    setLoading(true)
    setError('')
    try {
      const payload = {
        store_name: storeName.trim() || 'Supermercado',
        total_amount: purchaseTotal,
        notes: notes.trim() || 'Importação de Cupom Fiscal',
        items: items.map((it) => ({
          product_id: it.productId,
          name: it.name,
          barcode: it.barcode,
          quantity: it.quantity,
          unit_price: it.unitPrice,
          previous_unit_price: it.previousUnitPrice,
          category_id: it.categoryId,
        })),
      }

      await onImportSuccess(payload)
      onClose()
    } catch (err) {
      setError(`Erro ao salvar compra: ${err.message}`)
      setLoading(false)
    }
  }

  return (
    <div className="modal-backdrop" role="dialog" aria-modal="true">
      <div className="modal-card modal-xl nfe-modal nfe-modal--simple">
        <div className="modal-header">
          <div>
            <h2>Importar Nota Fiscal</h2>
            <p>
              Traga os produtos da nota para o estoque e confira os dados antes de salvar.
            </p>
          </div>
          <button type="button" className="btn-close" onClick={onClose} aria-label="Fechar">
            ×
          </button>
        </div>

        <div className="modal-body">
          {error && (
            <div className="nfe-import-feedback mb-4">
              <div className="form-error" role="alert">{error}</div>
              {portalUrl && (
                <a className="nfe-open-portal" href={portalUrl} target="_blank" rel="noreferrer">
                  Abrir consulta oficial da SEFAZ ↗
                </a>
              )}
            </div>
          )}

          {/* Fluxo simples para importar uma nota */}
          {!parsedData ? (
            <div className="nfe-import-simple">
              <section className="nfe-access-card" aria-labelledby="nfe-access-title">
                <div className="nfe-access-heading">
                  <span className="nfe-access-icon" aria-hidden="true">▤</span>
                  <div>
                    <h3 id="nfe-access-title">Chave de acesso da nota</h3>
                    <p>Digite os 44 números impressos perto do código de barras do cupom.</p>
                  </div>
                </div>

                <div className="nfe-key-input-wrap">
                  <input
                    id="nfe-access-key"
                    type="text"
                    inputMode="numeric"
                    autoComplete="off"
                    maxLength={44}
                    value={accessKeyInput}
                    onChange={(event) => handleAccessKeyChange(event.target.value)}
                    onPaste={(event) => {
                      const pasted = event.clipboardData.getData('text')
                      if (pasted) {
                        event.preventDefault()
                        handleAccessKeyChange(pasted)
                      }
                    }}
                    placeholder="Chave de acesso (44 números)"
                    aria-label="Chave de acesso da nota, 44 números"
                    disabled={loading}
                  />
                  <button type="button" onClick={handlePasteAccessKey} aria-label="Colar chave da área de transferência" disabled={loading}>▣</button>
                </div>

                <div className="nfe-key-progress" aria-hidden="true"><span style={{ width: `${(accessKeyInput.length / 44) * 100}%` }} /></div>
                <div className="nfe-key-meta">
                  <span>{accessKeyInput.length} de 44 números</span>
                  <span className="nfe-country-tag">● BR</span>
                </div>

                <button type="button" className="nfe-key-submit" onClick={handleAccessKeySubmit} disabled={loading}>
                  {loading ? 'Buscando nota…' : '⌕  Buscar produtos da nota'}
                </button>
              </section>

              <div className="nfe-alternatives">
                <div className="nfe-alternatives-label"><span>ou use uma alternativa</span></div>
                <div className="nfe-alternative-actions">
                  <button type="button" className="nfe-secondary-button nfe-secondary-button--accent" onClick={() => setScannerOpen(true)} disabled={loading}>▦ <span>Ler QR Code</span></button>
                  <input
                    ref={fileInputRef}
                    type="file"
                    accept="image/*"
                    capture="environment"
                    className="sr-only"
                    onChange={(event) => {
                      const file = event.target.files?.[0]
                      if (file) void handleImageFile(file)
                      event.target.value = ''
                    }}
                  />
                  <button type="button" className="nfe-secondary-button" onClick={() => fileInputRef.current?.click()} disabled={loading}>▣ <span>Foto do cupom</span></button>
                </div>
                <input
                  ref={xmlInputRef}
                  type="file"
                  accept=".xml,text/xml,application/xml"
                  className="sr-only"
                  onChange={(event) => {
                    const file = event.target.files?.[0]
                    if (file) void handleXmlFile(file)
                    event.target.value = ''
                  }}
                />
                <button type="button" className="nfe-xml-link" onClick={() => xmlInputRef.current?.click()} disabled={loading}>⇧ <span>Tenho o arquivo XML da nota</span></button>
              </div>

              {loading && <div className="nfe-simple-loading" role="status"><span className="spinner" />{loadingProgress}</div>}
              <Suspense fallback={null}>
                {scannerOpen && <BarcodeScannerModal isOpen onClose={() => setScannerOpen(false)} onScanSuccess={handleQrScan} />}
              </Suspense>
            </div>
          ) : (
            /* TELA DE REVISÃO E CONFERÊNCIA PRÉ-ESTOQUE */
            <div className="nfe-review-screen">
              <div className="review-meta-bar">
                <div className="form-group flex-2">
                  <label htmlFor="nfe-store-name">Estabelecimento / Supermercado</label>
                  <input
                    id="nfe-store-name"
                    type="text"
                    className="input-field"
                    value={storeName}
                    onChange={(e) => setStoreName(e.target.value)}
                  />
                </div>

                <div className="form-group flex-3">
                  <label htmlFor="nfe-notes">Observações da Compra</label>
                  <input
                    id="nfe-notes"
                    type="text"
                    className="input-field"
                    value={notes}
                    onChange={(e) => setNotes(e.target.value)}
                  />
                </div>

                <div className="review-source-tag">
                  <small>Origem:</small>
                  <span className="badge-pill">{parsedData.sourceLabel}</span>
                </div>
              </div>

              <div className="review-table-container">
                <table className="erp-table review-table">
                  <thead>
                    <tr>
                      <th>Produto / Descrição</th>
                      <th style={{ width: '130px' }}>Código / EAN</th>
                      <th style={{ width: '170px' }}>Categoria</th>
                      <th style={{ width: '110px' }}>Qtd</th>
                      <th style={{ width: '130px' }}>Preço Unit. (R$)</th>
                      <th style={{ width: '130px', textAlign: 'right' }}>Total (R$)</th>
                      <th style={{ width: '50px' }}></th>
                    </tr>
                  </thead>
                  <tbody>
                    {items.map((item) => (
                      <tr key={item.id}>
                        <td data-label="Produto / descrição">
                          <input
                            type="text"
                            className="input-inline"
                            value={item.name}
                            onChange={(e) => handleUpdateItem(item.id, 'name', e.target.value)}
                          />
                          <div className="item-stock-status">
                            {item.isExisting ? (
                              <span className="badge-success-sm" title="Produto já existe no seu estoque">
                                🟢 Já no estoque (atual: {item.currentStock} {item.unit})
                              </span>
                            ) : (
                              <span className="badge-new-sm" title="Será cadastrado como novo produto">
                                🆕 Novo produto
                              </span>
                            )}
                          </div>
                        </td>

                        <td data-label="Código / EAN">
                          <input
                            type="text"
                            className="input-inline mono"
                            placeholder="Sem EAN"
                            value={item.barcode}
                            onChange={(e) => handleUpdateItem(item.id, 'barcode', e.target.value)}
                          />
                        </td>

                        <td data-label="Categoria">
                          <select
                            className="input-inline"
                            value={item.categoryId || ''}
                            onChange={(e) => handleUpdateItem(item.id, 'categoryId', e.target.value)}
                          >
                            {categories.map((c) => (
                              <option key={c.id} value={c.id}>
                                {c.name}
                              </option>
                            ))}
                          </select>
                        </td>

                        <td data-label="Quantidade">
                          <div className="qty-unit-cell">
                            <input
                              type="number"
                              step="any"
                              min="0.01"
                              className="input-inline qty-num"
                              value={item.quantity}
                              onChange={(e) => handleUpdateItem(item.id, 'quantity', e.target.value)}
                            />
                            <span className="unit-label">{item.unit}</span>
                          </div>
                        </td>

                        <td data-label="Preço unitário">
                          <input
                            type="number"
                            step="0.01"
                            min="0"
                            className="input-inline text-right"
                            value={item.unitPrice}
                            onChange={(e) => handleUpdateItem(item.id, 'unitPrice', e.target.value)}
                          />
                        </td>

                        <td style={{ textAlign: 'right' }} data-label="Total">
                          <strong className="item-total-val">
                            R$ {Number(item.totalPrice).toFixed(2)}
                          </strong>
                        </td>

                        <td data-label="Remover">
                          <button
                            type="button"
                            className="btn-icon-danger"
                            title="Remover item"
                            onClick={() => handleRemoveItem(item.id)}
                          >
                            🗑️
                          </button>
                        </td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              </div>

              <div className="review-footer-bar">
                <button
                  type="button"
                  className="btn btn-secondary btn-sm"
                  onClick={handleAddNewItem}
                >
                  + Adicionar Outro Item Manualmente
                </button>

                <div className="review-totals">
                  <div className="totals-info">
                    <span>
                      <strong>{items.length} itens</strong> ({computedUnits.toFixed(2)} un)
                    </span>
                    <strong className="grand-total">
                      Total financeiro: R$ {purchaseTotal.toLocaleString('pt-BR', { minimumFractionDigits: 2, maximumFractionDigits: 2 })}
                    </strong>
                    {invoiceTotal > 0 && (
                      <span>
                        Total identificado na NFC-e: R$ {invoiceTotal.toLocaleString('pt-BR', { minimumFractionDigits: 2, maximumFractionDigits: 2 })}
                        {hasPriceEdits ? ' (o valor salvo seguirá os itens alterados)' : ''}
                      </span>
                    )}
                    {parsedData.totalAmountIsEstimated && (
                      <span className="nfe-total-estimated">O total foi estimado pela soma dos itens. Confira com o valor impresso no cupom.</span>
                    )}
                    {invoiceTotal > 0 && !hasPriceEdits && Math.abs(invoiceTotal - computedTotal) >= 0.01 && (
                      <span className="text-muted">
                        A soma dos itens difere do total da nota; o financeiro usará o total informado pela NFC-e.
                      </span>
                    )}
                  </div>

                  <div className="review-actions">
                    <button
                      type="button"
                      className="btn btn-secondary"
                      onClick={() => setParsedData(null)}
                      disabled={loading}
                    >
                      Ler Outro Cupom
                    </button>
                    <button
                      type="button"
                      className="btn btn-success btn-lg"
                      onClick={handleConfirmImport}
                      disabled={loading || items.length === 0}
                    >
                      {loading ? 'Salvando...' : '✅ Confirmar e Enviar para o Estoque'}
                    </button>
                  </div>
                </div>
              </div>
            </div>
          )}
        </div>
      </div>
    </div>
  )
}

