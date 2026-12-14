; 挂钩跳板：保存全部易失寄存器与 XMM，调用计数函数后跳回 trampoline。
; 与目标函数签名无关，因此不需要推断 CComposition::PreRender 的参数。
EXTERN DwmHookTick:PROC
EXTERN g_trampoline:QWORD

.code
DwmHookThunk PROC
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
    call    DwmHookTick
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
    jmp     qword ptr [g_trampoline]
DwmHookThunk ENDP
END
