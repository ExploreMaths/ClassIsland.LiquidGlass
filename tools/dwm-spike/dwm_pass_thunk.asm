; PreRender 跳板：保存全部易失寄存器与 XMM，把 this 传给计数/绘制函数，再跳回 trampoline。
; 该跳板不改变栈上参数，返回前恢复现场，因此与目标函数的签名无关。
;
; 另有四个上下文捕获跳板：DWM 每帧都会调用 ID3D11DeviceContext 的绘制类方法，
; 在进入这些方法时从 rcx 直接读走真实的上下文指针，避免在堆里猜设备对象。
EXTERN DwmPassTick:PROC
EXTERN DwmPresentTick:PROC
EXTERN g_presentTrampoline:QWORD
EXTERN DwmDiscTick:PROC
EXTERN DwmAfterRenderAndPresentTick:PROC
EXTERN g_afterSelf:QWORD
EXTERN g_discTramp2:QWORD
EXTERN g_discTramp3:QWORD
EXTERN g_discTramp4:QWORD
EXTERN g_discTramp5:QWORD
EXTERN g_discTramp6:QWORD
EXTERN g_discTramp7:QWORD
EXTERN g_discTramp8:QWORD
EXTERN g_discTramp9:QWORD
EXTERN g_discTramp10:QWORD
EXTERN g_discTramp11:QWORD
EXTERN g_discTramp12:QWORD
EXTERN g_discTramp13:QWORD
EXTERN g_discTramp14:QWORD
EXTERN g_discTramp15:QWORD
EXTERN g_discTramp16:QWORD
EXTERN g_discTramp17:QWORD
EXTERN g_discTramp18:QWORD
EXTERN g_discTramp19:QWORD
EXTERN g_discTramp20:QWORD
EXTERN g_discTramp21:QWORD
EXTERN g_discTramp22:QWORD
EXTERN g_discTramp23:QWORD
EXTERN g_discTramp24:QWORD
EXTERN g_discTramp25:QWORD
EXTERN g_discTramp26:QWORD
EXTERN g_discTramp27:QWORD
EXTERN g_discTramp28:QWORD
EXTERN g_discTramp29:QWORD
EXTERN g_discTramp30:QWORD
EXTERN g_discTramp31:QWORD
EXTERN g_discTramp32:QWORD
EXTERN g_discTramp33:QWORD
EXTERN g_discTramp34:QWORD
EXTERN g_discTramp35:QWORD
EXTERN g_discTramp36:QWORD
EXTERN g_discTramp37:QWORD
EXTERN g_discTramp38:QWORD
EXTERN g_discTramp39:QWORD
EXTERN g_discTramp40:QWORD
EXTERN g_discTramp41:QWORD
EXTERN g_discTramp42:QWORD
EXTERN g_discTramp43:QWORD
EXTERN g_discTramp44:QWORD
EXTERN g_discTramp45:QWORD
EXTERN g_discTramp46:QWORD
EXTERN g_discTramp47:QWORD
EXTERN g_discTramp48:QWORD
EXTERN g_discTramp49:QWORD
EXTERN g_discTramp50:QWORD
EXTERN g_discTramp51:QWORD
EXTERN g_discTramp52:QWORD
EXTERN g_discTramp53:QWORD
EXTERN g_discTramp54:QWORD
EXTERN g_discTramp55:QWORD
EXTERN g_discTramp56:QWORD
EXTERN g_discTramp57:QWORD
EXTERN g_discTramp58:QWORD
EXTERN g_discTramp59:QWORD
EXTERN g_discTramp60:QWORD
EXTERN g_discTramp61:QWORD
EXTERN g_discTramp62:QWORD
EXTERN g_discTramp63:QWORD
EXTERN g_discTramp64:QWORD
EXTERN g_discTramp65:QWORD
EXTERN g_discTramp66:QWORD
EXTERN g_discTramp67:QWORD
EXTERN g_discTramp68:QWORD
EXTERN DwmCtxTick:PROC
EXTERN g_trampoline:QWORD
EXTERN g_ctxOrig12:QWORD
EXTERN g_ctxOrig13:QWORD
EXTERN g_ctxOrig33:QWORD
EXTERN g_ctxOrig34:QWORD
EXTERN g_ctxOrig46:QWORD
EXTERN g_ctxOrig47:QWORD
EXTERN g_ctxOrig57:QWORD
EXTERN g_slotArg0:QWORD
EXTERN g_slotArg1:QWORD
EXTERN g_slotArg2:QWORD
EXTERN g_slotArg3:QWORD
EXTERN g_slotArg4:QWORD
EXTERN g_presentArg1:QWORD
EXTERN g_presentArg2:QWORD

.code
EXTERN g_passSelf:QWORD
DwmPassThunk PROC
    ; 先保存 this，再正常进入原函数（与原逻辑一致，不改变入口状态）。
    push    r11
    push    r10
    push    r9
    push    r8
    push    rdx
    push    rcx
    push    rax
    sub     rsp, 0B0h
    movdqu  xmmword ptr [rsp+20h], xmm0
    movdqu  xmmword ptr [rsp+30h], xmm1
    movdqu  xmmword ptr [rsp+40h], xmm2
    movdqu  xmmword ptr [rsp+50h], xmm3
    movdqu  xmmword ptr [rsp+60h], xmm4
    movdqu  xmmword ptr [rsp+70h], xmm5
    mov     rax, qword ptr [rsp+0B8h]
    mov     qword ptr [g_passSelf], rax
    movdqu  xmm0, xmmword ptr [rsp+20h]
    movdqu  xmm1, xmmword ptr [rsp+30h]
    movdqu  xmm2, xmmword ptr [rsp+40h]
    movdqu  xmm3, xmmword ptr [rsp+50h]
    movdqu  xmm4, xmmword ptr [rsp+60h]
    movdqu  xmm5, xmmword ptr [rsp+70h]
    add     rsp, 0B0h
    pop     rax
    pop     rcx
    pop     rdx
    pop     r8
    pop     r9
    pop     r10
    pop     r11
    sub     rsp, 28h                          ; 影子空间 32 字节 + 8 字节对齐：避免被调函数把 r8/r9 等溢出到原返回地址上
    call    qword ptr [g_trampoline]       ; 原样执行 PostRender，返回后在其之后绘制
    add     rsp, 28h
    push    r11
    push    r10
    push    r9
    push    r8
    push    rdx
    push    rcx
    push    rax                              ; 保留返回值
    sub     rsp, 0B0h
    movdqu  xmmword ptr [rsp+20h], xmm0
    movdqu  xmmword ptr [rsp+30h], xmm1
    movdqu  xmmword ptr [rsp+40h], xmm2
    movdqu  xmmword ptr [rsp+50h], xmm3
    movdqu  xmmword ptr [rsp+60h], xmm4
    movdqu  xmmword ptr [rsp+70h], xmm5
    mov     rcx, qword ptr [g_passSelf]
    call    DwmPassTick
    movdqu  xmm0, xmmword ptr [rsp+20h]
    movdqu  xmm1, xmmword ptr [rsp+30h]
    movdqu  xmm2, xmmword ptr [rsp+40h]
    movdqu  xmm3, xmmword ptr [rsp+50h]
    movdqu  xmm4, xmmword ptr [rsp+60h]
    movdqu  xmm5, xmmword ptr [rsp+70h]
    add     rsp, 0B0h
    pop     rax
    pop     rcx
    pop     rdx
    pop     r8
    pop     r9
    pop     r10
    pop     r11
    ret
DwmPassThunk ENDP

; 公共段：保存易失寄存器，rcx 保持为 this，edx 传槽位号，调用 C 侧记录后恢复现场。
DwmCtxSaveAndCall MACRO slotId
    push    rax
    push    rcx
    push    rdx
    push    r8
    push    r9
    push    r10
    push    r11
    sub     rsp, 30h
    mov     qword ptr [g_slotArg0], rdx
    mov     qword ptr [g_slotArg1], r8
    mov     edx, slotId
    call    DwmCtxTick
    add     rsp, 30h
    pop     r11
    pop     r10
    pop     r9
    pop     r8
    pop     rdx
    pop     rcx
    pop     rax
ENDM

DwmCtxThunk12 PROC
    DwmCtxSaveAndCall 12
    jmp     qword ptr [g_ctxOrig12]
DwmCtxThunk12 ENDP

DwmCtxThunk13 PROC
    DwmCtxSaveAndCall 13
    jmp     qword ptr [g_ctxOrig13]
DwmCtxThunk13 ENDP

DwmCtxThunk33 PROC
    DwmCtxSaveAndCall 33
    jmp     qword ptr [g_ctxOrig33]
DwmCtxThunk33 ENDP

DwmCtxThunk34 PROC
    DwmCtxSaveAndCall 34
    jmp     qword ptr [g_ctxOrig34]
DwmCtxThunk34 ENDP

; 带 5 个参数的槽位跳板：额外保存第 5 个栈参数（rcx 之后的第 4 个：src 资源等）。
DwmCtxSaveAndCall5 MACRO slotId
    push    rax
    push    rcx
    push    rdx
    push    r8
    push    r9
    push    r10
    push    r11
    sub     rsp, 40h
    mov     qword ptr [g_slotArg0], rdx
    mov     qword ptr [g_slotArg1], r8
    mov     qword ptr [g_slotArg2], r9
    mov     rax, qword ptr [rsp+0A0h]
    mov     qword ptr [g_slotArg3], rax
    mov     rax, qword ptr [rsp+0B0h]
    mov     qword ptr [g_slotArg4], rax
    mov     edx, slotId
    call    DwmCtxTick
    add     rsp, 40h
    pop     r11
    pop     r10
    pop     r9
    pop     r8
    pop     rdx
    pop     rcx
    pop     rax
ENDM

DwmCtxThunk46 PROC
    DwmCtxSaveAndCall5 46
    jmp     qword ptr [g_ctxOrig46]
DwmCtxThunk46 ENDP

DwmCtxThunk47 PROC
    DwmCtxSaveAndCall5 47
    jmp     qword ptr [g_ctxOrig47]
DwmCtxThunk47 ENDP

DwmCtxThunk57 PROC
    DwmCtxSaveAndCall5 57
    jmp     qword ptr [g_ctxOrig57]
DwmCtxThunk57 ENDP



DwmPresentThunk PROC
    push    r11
    push    r10
    push    r9
    push    r8
    push    rdx
    push    rcx
    push    rax
    sub     rsp, 0B0h
    movdqu  xmmword ptr [rsp+20h], xmm0
    movdqu  xmmword ptr [rsp+30h], xmm1
    movdqu  xmmword ptr [rsp+40h], xmm2
    movdqu  xmmword ptr [rsp+50h], xmm3
    movdqu  xmmword ptr [rsp+60h], xmm4
    movdqu  xmmword ptr [rsp+70h], xmm5
    mov     rcx, qword ptr [rsp+0B8h]
    mov     qword ptr [g_presentArg1], rdx
    mov     qword ptr [g_presentArg2], r8
    call    DwmPresentTick
    movdqu  xmm0, xmmword ptr [rsp+20h]
    movdqu  xmm1, xmmword ptr [rsp+30h]
    movdqu  xmm2, xmmword ptr [rsp+40h]
    movdqu  xmm3, xmmword ptr [rsp+50h]
    movdqu  xmm4, xmmword ptr [rsp+60h]
    movdqu  xmm5, xmmword ptr [rsp+70h]
    add     rsp, 0B0h
    pop     rax
    pop     rcx
    pop     rdx
    pop     r8
    pop     r9
    pop     r10
    pop     r11
    jmp     qword ptr [g_presentTrampoline]
DwmPresentThunk ENDP


; 通用发现跳板：rcx 保持为 this，edx 传编号，调用 DwmDiscTick 后恢复现场。
DwmDiscSaveAndCall MACRO idVal
    push    r11
    push    r10
    push    r9
    push    r8
    push    rdx
    push    rcx
    push    rax
    sub     rsp, 0B0h
    movdqu  xmmword ptr [rsp+20h], xmm0
    movdqu  xmmword ptr [rsp+30h], xmm1
    movdqu  xmmword ptr [rsp+40h], xmm2
    movdqu  xmmword ptr [rsp+50h], xmm3
    movdqu  xmmword ptr [rsp+60h], xmm4
    movdqu  xmmword ptr [rsp+70h], xmm5
    mov     rcx, qword ptr [rsp+0B8h]
    mov     edx, idVal
    mov     r8, qword ptr [rsp+0C0h]          ; 原始 rdx 作为第三个参数传入（诊断读取入口参数）
    mov     r9, qword ptr [rsp+0C8h]          ; 原始 r8 作为第四个参数传入
    call    DwmDiscTick
    movdqu  xmm0, xmmword ptr [rsp+20h]
    movdqu  xmm1, xmmword ptr [rsp+30h]
    movdqu  xmm2, xmmword ptr [rsp+40h]
    movdqu  xmm3, xmmword ptr [rsp+50h]
    movdqu  xmm4, xmmword ptr [rsp+60h]
    movdqu  xmm5, xmmword ptr [rsp+70h]
    add     rsp, 0B0h
    pop     rax
    pop     rcx
    pop     rdx
    pop     r8
    pop     r9
    pop     r10
    pop     r11
ENDM

DwmDiscThunk2 PROC
    DwmDiscSaveAndCall 2
    jmp     qword ptr [g_discTramp2]
DwmDiscThunk2 ENDP

DwmDiscThunk3 PROC
    DwmDiscSaveAndCall 3
    jmp     qword ptr [g_discTramp3]
DwmDiscThunk3 ENDP

DwmDiscThunk4 PROC
    DwmDiscSaveAndCall 4
    jmp     qword ptr [g_discTramp4]
DwmDiscThunk4 ENDP

DwmDiscThunk5 PROC
    DwmDiscSaveAndCall 5
    jmp     qword ptr [g_discTramp5]
DwmDiscThunk5 ENDP

DwmDiscThunk6 PROC
    DwmDiscSaveAndCall 6
    jmp     qword ptr [g_discTramp6]
DwmDiscThunk6 ENDP

DwmDiscThunk7 PROC
    DwmDiscSaveAndCall 7
    jmp     qword ptr [g_discTramp7]
DwmDiscThunk7 ENDP

DwmDiscThunk8 PROC
    DwmDiscSaveAndCall 8
    jmp     qword ptr [g_discTramp8]
DwmDiscThunk8 ENDP

DwmDiscThunk9 PROC
    DwmDiscSaveAndCall 9
    jmp     qword ptr [g_discTramp9]
DwmDiscThunk9 ENDP

DwmDiscThunk10 PROC
    DwmDiscSaveAndCall 10
    jmp     qword ptr [g_discTramp10]
DwmDiscThunk10 ENDP

DwmDiscThunk11 PROC
    DwmDiscSaveAndCall 11
    jmp     qword ptr [g_discTramp11]
DwmDiscThunk11 ENDP

DwmDiscThunk12 PROC
    DwmDiscSaveAndCall 12
    jmp     qword ptr [g_discTramp12]
DwmDiscThunk12 ENDP

DwmDiscThunk13 PROC
    DwmDiscSaveAndCall 13
    jmp     qword ptr [g_discTramp13]
DwmDiscThunk13 ENDP

DwmDiscThunk14 PROC
    DwmDiscSaveAndCall 14
    jmp     qword ptr [g_discTramp14]
DwmDiscThunk14 ENDP

DwmDiscThunk15 PROC
    DwmDiscSaveAndCall 15
    jmp     qword ptr [g_discTramp15]
DwmDiscThunk15 ENDP

DwmDiscThunk16 PROC
    DwmDiscSaveAndCall 16
    jmp     qword ptr [g_discTramp16]
DwmDiscThunk16 ENDP

DwmDiscThunk17 PROC
    DwmDiscSaveAndCall 17
    jmp     qword ptr [g_discTramp17]
DwmDiscThunk17 ENDP

DwmDiscThunk18 PROC
    DwmDiscSaveAndCall 18
    jmp     qword ptr [g_discTramp18]
DwmDiscThunk18 ENDP

DwmDiscThunk19 PROC
    DwmDiscSaveAndCall 19
    jmp     qword ptr [g_discTramp19]
DwmDiscThunk19 ENDP

DwmDiscThunk20 PROC
    DwmDiscSaveAndCall 20
    jmp     qword ptr [g_discTramp20]
DwmDiscThunk20 ENDP

DwmDiscThunk21 PROC
    DwmDiscSaveAndCall 21
    jmp     qword ptr [g_discTramp21]
DwmDiscThunk21 ENDP

DwmDiscThunk22 PROC
    DwmDiscSaveAndCall 22
    jmp     qword ptr [g_discTramp22]
DwmDiscThunk22 ENDP

DwmDiscThunk23 PROC
    DwmDiscSaveAndCall 23
    jmp     qword ptr [g_discTramp23]
DwmDiscThunk23 ENDP

DwmDiscThunk24 PROC
    DwmDiscSaveAndCall 24
    jmp     qword ptr [g_discTramp24]
DwmDiscThunk24 ENDP

DwmDiscThunk25 PROC
    DwmDiscSaveAndCall 25
    jmp     qword ptr [g_discTramp25]
DwmDiscThunk25 ENDP

DwmDiscThunk26 PROC
    DwmDiscSaveAndCall 26
    jmp     qword ptr [g_discTramp26]
DwmDiscThunk26 ENDP

DwmDiscThunk27 PROC
    DwmDiscSaveAndCall 27
    jmp     qword ptr [g_discTramp27]
DwmDiscThunk27 ENDP

DwmDiscThunk28 PROC
    DwmDiscSaveAndCall 28
    jmp     qword ptr [g_discTramp28]
DwmDiscThunk28 ENDP

DwmDiscThunk29 PROC
    DwmDiscSaveAndCall 29
    jmp     qword ptr [g_discTramp29]
DwmDiscThunk29 ENDP

DwmDiscThunk30 PROC
    DwmDiscSaveAndCall 30
    jmp     qword ptr [g_discTramp30]
DwmDiscThunk30 ENDP

DwmDiscThunk31 PROC
    DwmDiscSaveAndCall 31
    jmp     qword ptr [g_discTramp31]
DwmDiscThunk31 ENDP

DwmDiscThunk32 PROC
    DwmDiscSaveAndCall 32
    jmp     qword ptr [g_discTramp32]
DwmDiscThunk32 ENDP

DwmDiscThunk33 PROC
    DwmDiscSaveAndCall 33
    jmp     qword ptr [g_discTramp33]
DwmDiscThunk33 ENDP

DwmDiscThunk34 PROC
    DwmDiscSaveAndCall 34
    jmp     qword ptr [g_discTramp34]
DwmDiscThunk34 ENDP

DwmDiscThunk35 PROC
    DwmDiscSaveAndCall 35
    jmp     qword ptr [g_discTramp35]
DwmDiscThunk35 ENDP

DwmDiscThunk36 PROC
    DwmDiscSaveAndCall 36
    jmp     qword ptr [g_discTramp36]
DwmDiscThunk36 ENDP

DwmDiscThunk37 PROC
    DwmDiscSaveAndCall 37
    jmp     qword ptr [g_discTramp37]
DwmDiscThunk37 ENDP

DwmDiscThunk38 PROC
    DwmDiscSaveAndCall 38
    jmp     qword ptr [g_discTramp38]
DwmDiscThunk38 ENDP

DwmDiscThunk39 PROC
    DwmDiscSaveAndCall 39
    jmp     qword ptr [g_discTramp39]
DwmDiscThunk39 ENDP

DwmDiscThunk40 PROC
    DwmDiscSaveAndCall 40
    jmp     qword ptr [g_discTramp40]
DwmDiscThunk40 ENDP

DwmDiscThunk41 PROC
    DwmDiscSaveAndCall 41
    jmp     qword ptr [g_discTramp41]
DwmDiscThunk41 ENDP

DwmDiscThunk42 PROC
    DwmDiscSaveAndCall 42
    jmp     qword ptr [g_discTramp42]
DwmDiscThunk42 ENDP

DwmDiscThunk43 PROC
    DwmDiscSaveAndCall 43
    jmp     qword ptr [g_discTramp43]
DwmDiscThunk43 ENDP

DwmDiscThunk44 PROC
    DwmDiscSaveAndCall 44
    jmp     qword ptr [g_discTramp44]
DwmDiscThunk44 ENDP

DwmDiscThunk45 PROC
    DwmDiscSaveAndCall 45
    jmp     qword ptr [g_discTramp45]
DwmDiscThunk45 ENDP

DwmDiscThunk46 PROC
    DwmDiscSaveAndCall 46
    jmp     qword ptr [g_discTramp46]
DwmDiscThunk46 ENDP

DwmDiscThunk47 PROC
    DwmDiscSaveAndCall 47
    jmp     qword ptr [g_discTramp47]
DwmDiscThunk47 ENDP

DwmDiscThunk48 PROC
    DwmDiscSaveAndCall 48
    jmp     qword ptr [g_discTramp48]
DwmDiscThunk48 ENDP

DwmDiscThunk49 PROC
    DwmDiscSaveAndCall 49
    jmp     qword ptr [g_discTramp49]
DwmDiscThunk49 ENDP

DwmDiscThunk50 PROC
    DwmDiscSaveAndCall 50
    jmp     qword ptr [g_discTramp50]
DwmDiscThunk50 ENDP

DwmDiscThunk51 PROC
    DwmDiscSaveAndCall 51
    jmp     qword ptr [g_discTramp51]
DwmDiscThunk51 ENDP

DwmDiscThunk52 PROC
    DwmDiscSaveAndCall 52
    jmp     qword ptr [g_discTramp52]
DwmDiscThunk52 ENDP

DwmDiscThunk53 PROC
    DwmDiscSaveAndCall 53
    jmp     qword ptr [g_discTramp53]
DwmDiscThunk53 ENDP

DwmDiscThunk54 PROC
    DwmDiscSaveAndCall 54
    jmp     qword ptr [g_discTramp54]
DwmDiscThunk54 ENDP

DwmDiscThunk55 PROC
    DwmDiscSaveAndCall 55
    jmp     qword ptr [g_discTramp55]
DwmDiscThunk55 ENDP

DwmDiscThunk56 PROC
    DwmDiscSaveAndCall 56
    jmp     qword ptr [g_discTramp56]
DwmDiscThunk56 ENDP

DwmDiscThunk57 PROC
    DwmDiscSaveAndCall 57
    jmp     qword ptr [g_discTramp57]
DwmDiscThunk57 ENDP

DwmDiscThunk58 PROC
    DwmDiscSaveAndCall 58
    jmp     qword ptr [g_discTramp58]
DwmDiscThunk58 ENDP

DwmDiscThunk59 PROC
    DwmDiscSaveAndCall 59
    jmp     qword ptr [g_discTramp59]
DwmDiscThunk59 ENDP

DwmDiscThunk60 PROC
    DwmDiscSaveAndCall 60
    jmp     qword ptr [g_discTramp60]
DwmDiscThunk60 ENDP

DwmDiscThunk61 PROC
    DwmDiscSaveAndCall 61
    jmp     qword ptr [g_discTramp61]
DwmDiscThunk61 ENDP

DwmDiscThunk62 PROC
    DwmDiscSaveAndCall 62
    jmp     qword ptr [g_discTramp62]
DwmDiscThunk62 ENDP

DwmDiscThunk63 PROC
    DwmDiscSaveAndCall 63
    jmp     qword ptr [g_discTramp63]
DwmDiscThunk63 ENDP

DwmDiscThunk64 PROC
    DwmDiscSaveAndCall 64
    jmp     qword ptr [g_discTramp64]
DwmDiscThunk64 ENDP

DwmDiscThunk65 PROC
    DwmDiscSaveAndCall 65
    jmp     qword ptr [g_discTramp65]
DwmDiscThunk65 ENDP

DwmDiscThunk66 PROC
    DwmDiscSaveAndCall 66
    jmp     qword ptr [g_discTramp66]
DwmDiscThunk66 ENDP

DwmDiscThunk67 PROC
    DwmDiscSaveAndCall 67
    jmp     qword ptr [g_discTramp67]
DwmDiscThunk67 ENDP

DwmDiscThunk68 PROC
    DwmDiscSaveAndCall 68
    jmp     qword ptr [g_discTramp68]
DwmDiscThunk68 ENDP

EXTERN DwmScTick:PROC
EXTERN g_scTramp8:QWORD
EXTERN g_scTramp22:QWORD
DwmScSaveAndCall MACRO idv
    push    rax
    push    rcx
    push    rdx
    push    r8
    push    r9
    push    r10
    push    r11
    sub     rsp, 90h
    movdqu  xmmword ptr [rsp+20h], xmm0
    movdqu  xmmword ptr [rsp+30h], xmm1
    movdqu  xmmword ptr [rsp+40h], xmm2
    movdqu  xmmword ptr [rsp+50h], xmm3
    movdqu  xmmword ptr [rsp+60h], xmm4
    movdqu  xmmword ptr [rsp+70h], xmm5
    ; 原始 rcx 在 [rsp+90h+7*8-8] = [rsp+0xC8]? 这里按压栈顺序取：push 顺序 rax,rcx,rdx,r8,r9,r10,r11，
    ; 之后 sub 90h，因此 rcx 位于 rsp + 90h + 5*8 = rsp + 0xB8。
    mov     rcx, [rsp+0B8h]
    mov     edx, idv
    call    DwmScTick
    movdqu  xmm0, xmmword ptr [rsp+20h]
    movdqu  xmm1, xmmword ptr [rsp+30h]
    movdqu  xmm2, xmmword ptr [rsp+40h]
    movdqu  xmm3, xmmword ptr [rsp+50h]
    movdqu  xmm4, xmmword ptr [rsp+60h]
    movdqu  xmm5, xmmword ptr [rsp+70h]
    add     rsp, 90h
    pop     r11
    pop     r10
    pop     r9
    pop     r8
    pop     rdx
    pop     rcx
    pop     rax
ENDM
DwmScThunk8 PROC
    DwmScSaveAndCall 8
    jmp     qword ptr [g_scTramp8]
DwmScThunk8 ENDP
DwmScThunk22 PROC
    DwmScSaveAndCall 22
    jmp     qword ptr [g_scTramp22]
DwmScThunk22 ENDP

; RenderAndPresent 后置跳板：先原样执行 CRenderTargetManager::RenderAndPresent（会重绘并呈现整帧），
; 返回后再调用 C 侧把玻璃画进刚刚被重写过的渲染目标，使玻璃随最终呈现上屏。
DwmAfterThunk8 PROC
    push    r11
    push    r10
    push    r9
    push    r8
    push    rdx
    push    rcx
    push    rax
    sub     rsp, 0B0h
    movdqu  xmmword ptr [rsp+20h], xmm0
    movdqu  xmmword ptr [rsp+30h], xmm1
    movdqu  xmmword ptr [rsp+40h], xmm2
    movdqu  xmmword ptr [rsp+50h], xmm3
    movdqu  xmmword ptr [rsp+60h], xmm4
    movdqu  xmmword ptr [rsp+70h], xmm5
    mov     rax, qword ptr [rsp+0B8h]
    mov     qword ptr [g_afterSelf], rax
    movdqu  xmm0, xmmword ptr [rsp+20h]
    movdqu  xmm1, xmmword ptr [rsp+30h]
    movdqu  xmm2, xmmword ptr [rsp+40h]
    movdqu  xmm3, xmmword ptr [rsp+50h]
    movdqu  xmm4, xmmword ptr [rsp+60h]
    movdqu  xmm5, xmmword ptr [rsp+70h]
    add     rsp, 0B0h
    pop     rax
    pop     rcx
    pop     rdx
    pop     r8
    pop     r9
    pop     r10
    pop     r11
    sub     rsp, 28h                          ; 影子空间 32 字节 + 8 字节对齐：否则被调函数溢出 r8/r9 会覆盖原返回地址（表现为 rip=0）
    call    qword ptr [g_discTramp8]
    add     rsp, 28h
    push    r11
    push    r10
    push    r9
    push    r8
    push    rdx
    push    rcx
    push    rax
    sub     rsp, 0B0h
    movdqu  xmmword ptr [rsp+20h], xmm0
    movdqu  xmmword ptr [rsp+30h], xmm1
    movdqu  xmmword ptr [rsp+40h], xmm2
    movdqu  xmmword ptr [rsp+50h], xmm3
    movdqu  xmmword ptr [rsp+60h], xmm4
    movdqu  xmmword ptr [rsp+70h], xmm5
    mov     rcx, qword ptr [g_afterSelf]
    call    DwmAfterRenderAndPresentTick
    movdqu  xmm0, xmmword ptr [rsp+20h]
    movdqu  xmm1, xmmword ptr [rsp+30h]
    movdqu  xmm2, xmmword ptr [rsp+40h]
    movdqu  xmm3, xmmword ptr [rsp+50h]
    movdqu  xmm4, xmmword ptr [rsp+60h]
    movdqu  xmm5, xmmword ptr [rsp+70h]
    add     rsp, 0B0h
    pop     rax
    pop     rcx
    pop     rdx
    pop     r8
    pop     r9
    pop     r10
    pop     r11
    ret
DwmAfterThunk8 ENDP


; dcomp 表面呈现后置跳板：先原样执行原函数（会合成/提交桌面表面），返回后再调用 C 侧把玻璃条带
; 从输出纹理拷回渲染目标，赌上屏翻转发生在这串表面呈现调用之后。
EXTERN DwmAfterCsSurfacePresentTick:PROC
DwmAfterThunk29 PROC
    push    r11
    push    r10
    push    r9
    push    r8
    push    rdx
    push    rcx
    push    rax
    sub     rsp, 0B0h
    movdqu  xmmword ptr [rsp+20h], xmm0
    movdqu  xmmword ptr [rsp+30h], xmm1
    movdqu  xmmword ptr [rsp+40h], xmm2
    movdqu  xmmword ptr [rsp+50h], xmm3
    movdqu  xmmword ptr [rsp+60h], xmm4
    movdqu  xmmword ptr [rsp+70h], xmm5
    movdqu  xmm0, xmmword ptr [rsp+20h]
    movdqu  xmm1, xmmword ptr [rsp+30h]
    movdqu  xmm2, xmmword ptr [rsp+40h]
    movdqu  xmm3, xmmword ptr [rsp+50h]
    movdqu  xmm4, xmmword ptr [rsp+60h]
    movdqu  xmm5, xmmword ptr [rsp+70h]
    add     rsp, 0B0h
    pop     rax
    pop     rcx
    pop     rdx
    pop     r8
    pop     r9
    pop     r10
    pop     r11
    sub     rsp, 28h
    call    qword ptr [g_discTramp29]
    add     rsp, 28h
    push    r11
    push    r10
    push    r9
    push    r8
    push    rdx
    push    rcx
    push    rax
    sub     rsp, 0B0h
    movdqu  xmmword ptr [rsp+20h], xmm0
    movdqu  xmmword ptr [rsp+30h], xmm1
    movdqu  xmmword ptr [rsp+40h], xmm2
    movdqu  xmmword ptr [rsp+50h], xmm3
    movdqu  xmmword ptr [rsp+60h], xmm4
    movdqu  xmmword ptr [rsp+70h], xmm5
    call    DwmAfterCsSurfacePresentTick
    movdqu  xmm0, xmmword ptr [rsp+20h]
    movdqu  xmm1, xmmword ptr [rsp+30h]
    movdqu  xmm2, xmmword ptr [rsp+40h]
    movdqu  xmm3, xmmword ptr [rsp+50h]
    movdqu  xmm4, xmmword ptr [rsp+60h]
    movdqu  xmm5, xmmword ptr [rsp+70h]
    add     rsp, 0B0h
    pop     rax
    pop     rcx
    pop     rdx
    pop     r8
    pop     r9
    pop     r10
    pop     r11
    ret
DwmAfterThunk29 ENDP

DwmAfterThunk45 PROC
    push    r11
    push    r10
    push    r9
    push    r8
    push    rdx
    push    rcx
    push    rax
    sub     rsp, 0B0h
    movdqu  xmmword ptr [rsp+20h], xmm0
    movdqu  xmmword ptr [rsp+30h], xmm1
    movdqu  xmmword ptr [rsp+40h], xmm2
    movdqu  xmmword ptr [rsp+50h], xmm3
    movdqu  xmmword ptr [rsp+60h], xmm4
    movdqu  xmmword ptr [rsp+70h], xmm5
    movdqu  xmm0, xmmword ptr [rsp+20h]
    movdqu  xmm1, xmmword ptr [rsp+30h]
    movdqu  xmm2, xmmword ptr [rsp+40h]
    movdqu  xmm3, xmmword ptr [rsp+50h]
    movdqu  xmm4, xmmword ptr [rsp+60h]
    movdqu  xmm5, xmmword ptr [rsp+70h]
    add     rsp, 0B0h
    pop     rax
    pop     rcx
    pop     rdx
    pop     r8
    pop     r9
    pop     r10
    pop     r11
    sub     rsp, 28h
    call    qword ptr [g_discTramp45]
    add     rsp, 28h
    push    r11
    push    r10
    push    r9
    push    r8
    push    rdx
    push    rcx
    push    rax
    sub     rsp, 0B0h
    movdqu  xmmword ptr [rsp+20h], xmm0
    movdqu  xmmword ptr [rsp+30h], xmm1
    movdqu  xmmword ptr [rsp+40h], xmm2
    movdqu  xmmword ptr [rsp+50h], xmm3
    movdqu  xmmword ptr [rsp+60h], xmm4
    movdqu  xmmword ptr [rsp+70h], xmm5
    call    DwmAfterCsSurfacePresentTick
    movdqu  xmm0, xmmword ptr [rsp+20h]
    movdqu  xmm1, xmmword ptr [rsp+30h]
    movdqu  xmm2, xmmword ptr [rsp+40h]
    movdqu  xmm3, xmmword ptr [rsp+50h]
    movdqu  xmm4, xmmword ptr [rsp+60h]
    movdqu  xmm5, xmmword ptr [rsp+70h]
    add     rsp, 0B0h
    pop     rax
    pop     rcx
    pop     rdx
    pop     r8
    pop     r9
    pop     r10
    pop     r11
    ret
DwmAfterThunk45 ENDP

; CLegacySwapChain::Present 后置跳板：原函数体会把渲染目标重新绘回干净帧并呈现，
; 返回后再把玻璃条带写回渲染目标并拷进交换链两张后备缓冲，验证翻转/扫描是否读取这之后的内容。
EXTERN DwmAfterLegacyPresentTick:PROC
DwmAfterThunk2 PROC
    push    r11
    push    r10
    push    r9
    push    r8
    push    rdx
    push    rcx
    push    rax
    sub     rsp, 0B0h
    movdqu  xmmword ptr [rsp+20h], xmm0
    movdqu  xmmword ptr [rsp+30h], xmm1
    movdqu  xmmword ptr [rsp+40h], xmm2
    movdqu  xmmword ptr [rsp+50h], xmm3
    movdqu  xmmword ptr [rsp+60h], xmm4
    movdqu  xmmword ptr [rsp+70h], xmm5
    mov     rax, qword ptr [rsp+0B8h]
    mov     qword ptr [g_afterSelf], rax
    movdqu  xmm0, xmmword ptr [rsp+20h]
    movdqu  xmm1, xmmword ptr [rsp+30h]
    movdqu  xmm2, xmmword ptr [rsp+40h]
    movdqu  xmm3, xmmword ptr [rsp+50h]
    movdqu  xmm4, xmmword ptr [rsp+60h]
    movdqu  xmm5, xmmword ptr [rsp+70h]
    add     rsp, 0B0h
    pop     rax
    pop     rcx
    pop     rdx
    pop     r8
    pop     r9
    pop     r10
    pop     r11
    sub     rsp, 28h
    call    qword ptr [g_discTramp2]
    add     rsp, 28h
    push    r11
    push    r10
    push    r9
    push    r8
    push    rdx
    push    rcx
    push    rax
    sub     rsp, 0B0h
    movdqu  xmmword ptr [rsp+20h], xmm0
    movdqu  xmmword ptr [rsp+30h], xmm1
    movdqu  xmmword ptr [rsp+40h], xmm2
    movdqu  xmmword ptr [rsp+50h], xmm3
    movdqu  xmmword ptr [rsp+60h], xmm4
    movdqu  xmmword ptr [rsp+70h], xmm5
    mov     rcx, qword ptr [g_afterSelf]
    call    DwmAfterLegacyPresentTick
    movdqu  xmm0, xmmword ptr [rsp+20h]
    movdqu  xmm1, xmmword ptr [rsp+30h]
    movdqu  xmm2, xmmword ptr [rsp+40h]
    movdqu  xmm3, xmmword ptr [rsp+50h]
    movdqu  xmm4, xmmword ptr [rsp+60h]
    movdqu  xmm5, xmmword ptr [rsp+70h]
    add     rsp, 0B0h
    pop     rax
    pop     rcx
    pop     rdx
    pop     r8
    pop     r9
    pop     r10
    pop     r11
    ret
DwmAfterThunk2 ENDP

EXTERN DwmD2dTick:PROC
EXTERN g_d2dTramp:QWORD
DwmD2dHk PROC
    push    r11
    push    r10
    push    r9
    push    r8
    push    rdx
    push    rcx
    push    rax
    sub     rsp, 0B0h
    movdqu  xmmword ptr [rsp+20h], xmm0
    movdqu  xmmword ptr [rsp+30h], xmm1
    movdqu  xmmword ptr [rsp+40h], xmm2
    movdqu  xmmword ptr [rsp+50h], xmm3
    movdqu  xmmword ptr [rsp+60h], xmm4
    movdqu  xmmword ptr [rsp+70h], xmm5
    call    DwmD2dTick
    movdqu  xmm0, xmmword ptr [rsp+20h]
    movdqu  xmm1, xmmword ptr [rsp+30h]
    movdqu  xmm2, xmmword ptr [rsp+40h]
    movdqu  xmm3, xmmword ptr [rsp+50h]
    movdqu  xmm4, xmmword ptr [rsp+60h]
    movdqu  xmm5, xmmword ptr [rsp+70h]
    add     rsp, 0B0h
    pop     rax
    pop     rcx
    pop     rdx
    pop     r8
    pop     r9
    pop     r10
    pop     r11
    jmp     qword ptr [g_d2dTramp]
DwmD2dHk ENDP

EXTERN DwmDxgiPresentTick:PROC
EXTERN DwmCorePresentTickA:PROC
EXTERN DwmCorePresentTickB:PROC
EXTERN DwmCorePresentTickC:PROC
EXTERN g_corePresentTrampC:QWORD
DwmCorePresentThunkC PROC
    push    r11
    push    r10
    push    r9
    push    r8
    push    rdx
    push    rcx
    push    rax
    sub     rsp, 0B0h
    movdqu  xmmword ptr [rsp+20h], xmm0
    movdqu  xmmword ptr [rsp+30h], xmm1
    movdqu  xmmword ptr [rsp+40h], xmm2
    movdqu  xmmword ptr [rsp+50h], xmm3
    movdqu  xmmword ptr [rsp+60h], xmm4
    movdqu  xmmword ptr [rsp+70h], xmm5
    mov     rcx, qword ptr [rsp+0B8h]
    call    DwmCorePresentTickC
    movdqu  xmm0, xmmword ptr [rsp+20h]
    movdqu  xmm1, xmmword ptr [rsp+30h]
    movdqu  xmm2, xmmword ptr [rsp+40h]
    movdqu  xmm3, xmmword ptr [rsp+50h]
    movdqu  xmm4, xmmword ptr [rsp+60h]
    movdqu  xmm5, xmmword ptr [rsp+70h]
    add     rsp, 0B0h
    pop     rax
    pop     rcx
    pop     rdx
    pop     r8
    pop     r9
    pop     r10
    pop     r11
    jmp     qword ptr [g_corePresentTrampC]
DwmCorePresentThunkC ENDP

EXTERN g_corePresentTrampA:QWORD
EXTERN g_corePresentTrampB:QWORD
DwmCorePresentThunkA PROC
    push    r11
    push    r10
    push    r9
    push    r8
    push    rdx
    push    rcx
    push    rax
    sub     rsp, 0B0h
    movdqu  xmmword ptr [rsp+20h], xmm0
    movdqu  xmmword ptr [rsp+30h], xmm1
    movdqu  xmmword ptr [rsp+40h], xmm2
    movdqu  xmmword ptr [rsp+50h], xmm3
    movdqu  xmmword ptr [rsp+60h], xmm4
    movdqu  xmmword ptr [rsp+70h], xmm5
    mov     rcx, qword ptr [rsp+0B8h]
    call    DwmCorePresentTickA
    movdqu  xmm0, xmmword ptr [rsp+20h]
    movdqu  xmm1, xmmword ptr [rsp+30h]
    movdqu  xmm2, xmmword ptr [rsp+40h]
    movdqu  xmm3, xmmword ptr [rsp+50h]
    movdqu  xmm4, xmmword ptr [rsp+60h]
    movdqu  xmm5, xmmword ptr [rsp+70h]
    add     rsp, 0B0h
    pop     rax
    pop     rcx
    pop     rdx
    pop     r8
    pop     r9
    pop     r10
    pop     r11
    jmp     qword ptr [g_corePresentTrampA]
DwmCorePresentThunkA ENDP

DwmCorePresentThunkB PROC
    push    r11
    push    r10
    push    r9
    push    r8
    push    rdx
    push    rcx
    push    rax
    sub     rsp, 0B0h
    movdqu  xmmword ptr [rsp+20h], xmm0
    movdqu  xmmword ptr [rsp+30h], xmm1
    movdqu  xmmword ptr [rsp+40h], xmm2
    movdqu  xmmword ptr [rsp+50h], xmm3
    movdqu  xmmword ptr [rsp+60h], xmm4
    movdqu  xmmword ptr [rsp+70h], xmm5
    mov     rcx, qword ptr [rsp+0B8h]
    call    DwmCorePresentTickB
    movdqu  xmm0, xmmword ptr [rsp+20h]
    movdqu  xmm1, xmmword ptr [rsp+30h]
    movdqu  xmm2, xmmword ptr [rsp+40h]
    movdqu  xmm3, xmmword ptr [rsp+50h]
    movdqu  xmm4, xmmword ptr [rsp+60h]
    movdqu  xmm5, xmmword ptr [rsp+70h]
    add     rsp, 0B0h
    pop     rax
    pop     rcx
    pop     rdx
    pop     r8
    pop     r9
    pop     r10
    pop     r11
    jmp     qword ptr [g_corePresentTrampB]
DwmCorePresentThunkB ENDP

EXTERN g_outerPresentHr:QWORD
EXTERN g_outerPresentRet:QWORD
EXTERN g_dxgiPresentTramp:QWORD
DwmDxgiPresentThunk PROC
    push    r11
    push    r10
    push    r9
    push    r8
    push    rdx
    push    rcx
    push    rax
    sub     rsp, 0B0h
    movdqu  xmmword ptr [rsp+20h], xmm0
    movdqu  xmmword ptr [rsp+30h], xmm1
    movdqu  xmmword ptr [rsp+40h], xmm2
    movdqu  xmmword ptr [rsp+50h], xmm3
    movdqu  xmmword ptr [rsp+60h], xmm4
    movdqu  xmmword ptr [rsp+70h], xmm5
    mov     rcx, qword ptr [rsp+0B8h]
    call    DwmDxgiPresentTick
    movdqu  xmm0, xmmword ptr [rsp+20h]
    movdqu  xmm1, xmmword ptr [rsp+30h]
    movdqu  xmm2, xmmword ptr [rsp+40h]
    movdqu  xmm3, xmmword ptr [rsp+50h]
    movdqu  xmm4, xmmword ptr [rsp+60h]
    movdqu  xmm5, xmmword ptr [rsp+70h]
    add     rsp, 0B0h
    pop     rax
    pop     rcx
    pop     rdx
    pop     r8
    pop     r9
    pop     r10
    pop     r11
    lea     r10, [DwmDxgiPresentRetThunk]
    xchg    r10, qword ptr [rsp]
    mov     qword ptr [g_outerPresentRet], r10
    jmp     qword ptr [g_dxgiPresentTramp]
DwmDxgiPresentThunk ENDP

; 外层 Present 包装返回后：记录 HRESULT 再跳回原返回地址（只写内存，不动标志位以外的寄存器）。
DwmDxgiPresentRetThunk PROC
    mov     qword ptr [g_outerPresentHr], rax
    jmp     qword ptr [g_outerPresentRet]
DwmDxgiPresentRetThunk ENDP

; DXGI Present 包装内部转调的真正实现入口/返回钩子。
; 该函数带 5 个栈传参（见 dxgi 包装 41C60 的子调用，参数压在 [rsp+0x20]..[rsp+0x48]），
; 所以不能用 call trampoline（会把栈参数整体下移 0x28 导致实现读到垃圾）。
; 做法：前置打点后恢复原栈布局 jmp 进 trampoline；同时把栈顶返回地址换成 ReturnThunk，
; 实现函数 ret 回到这里做后置打点，最后再跳回包装原本的返回地址。
EXTERN DwmInnerPresentPreTick:PROC
EXTERN DwmInnerPresentPostTick:PROC
EXTERN g_innerPresentTramp:QWORD
EXTERN g_innerPresentRet:QWORD
EXTERN g_innerPresentHr:QWORD
DwmInnerPresentThunk PROC
    push    r11
    push    r10
    push    r9
    push    r8
    push    rdx
    push    rcx
    push    rax
    sub     rsp, 0B0h
    movdqu  xmmword ptr [rsp+20h], xmm0
    movdqu  xmmword ptr [rsp+30h], xmm1
    movdqu  xmmword ptr [rsp+40h], xmm2
    movdqu  xmmword ptr [rsp+50h], xmm3
    movdqu  xmmword ptr [rsp+60h], xmm4
    movdqu  xmmword ptr [rsp+70h], xmm5
    call    DwmInnerPresentPreTick
    movdqu  xmm0, xmmword ptr [rsp+20h]
    movdqu  xmm1, xmmword ptr [rsp+30h]
    movdqu  xmm2, xmmword ptr [rsp+40h]
    movdqu  xmm3, xmmword ptr [rsp+50h]
    movdqu  xmm4, xmmword ptr [rsp+60h]
    movdqu  xmm5, xmmword ptr [rsp+70h]
    add     rsp, 0B0h
    pop     rax
    pop     rcx
    pop     rdx
    pop     r8
    pop     r9
    pop     r10
    pop     r11
    lea     r10, [DwmInnerPresentReturnThunk]
    xchg    r10, qword ptr [rsp]
    mov     qword ptr [g_innerPresentRet], r10
    jmp     qword ptr [g_innerPresentTramp]
DwmInnerPresentThunk ENDP

DwmInnerPresentReturnThunk PROC
    push    r11
    push    r10
    push    r9
    push    r8
    push    rdx
    push    rcx
    push    rax
    sub     rsp, 0A8h
    mov     qword ptr [g_innerPresentHr], rax
    movdqu  xmmword ptr [rsp+20h], xmm0
    movdqu  xmmword ptr [rsp+30h], xmm1
    movdqu  xmmword ptr [rsp+40h], xmm2
    movdqu  xmmword ptr [rsp+50h], xmm3
    movdqu  xmmword ptr [rsp+60h], xmm4
    movdqu  xmmword ptr [rsp+70h], xmm5
    call    DwmInnerPresentPostTick
    movdqu  xmm0, xmmword ptr [rsp+20h]
    movdqu  xmm1, xmmword ptr [rsp+30h]
    movdqu  xmm2, xmmword ptr [rsp+40h]
    movdqu  xmm3, xmmword ptr [rsp+50h]
    movdqu  xmm4, xmmword ptr [rsp+60h]
    movdqu  xmm5, xmmword ptr [rsp+70h]
    add     rsp, 0A8h
    pop     rax
    pop     rcx
    pop     rdx
    pop     r8
    pop     r9
    pop     r10
    pop     r11
    jmp     qword ptr [g_innerPresentRet]
DwmInnerPresentReturnThunk ENDP



END
