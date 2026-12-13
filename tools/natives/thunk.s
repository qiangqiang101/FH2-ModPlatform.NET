.intel_syntax noprefix
# uint64 thunk(void* fn /*rcx*/, const uint64* slots /*rdx*/, uint64 count /*r8*/, double* xmm0_out /*r9*/)
# slots has max(count, 4) entries. Slot i < 4 goes to both its integer and its float register; the rest to the stack.
    push rbp
    push rbx
    push rsi
    push rdi
    mov rbp, rsp
    mov r10, rcx
    mov rsi, rdx
    mov rdi, r8
    mov rbx, r9
    mov rcx, rdi
    cmp rcx, 4
    jae 1f
    mov rcx, 4
1:  lea rcx, [rcx*8 + 15]
    and rcx, -16
    sub rsp, rcx
    and rsp, -16
    mov rcx, 4
2:  cmp rcx, rdi
    jae 3f
    mov rax, qword ptr [rsi + rcx*8]
    mov qword ptr [rsp + rcx*8], rax
    inc rcx
    jmp 2b
3:  mov rcx, qword ptr [rsi]
    mov rdx, qword ptr [rsi + 8]
    mov r8,  qword ptr [rsi + 16]
    mov r9,  qword ptr [rsi + 24]
    movq xmm0, qword ptr [rsi]
    movq xmm1, qword ptr [rsi + 8]
    movq xmm2, qword ptr [rsi + 16]
    movq xmm3, qword ptr [rsi + 24]
    call r10
    movsd qword ptr [rbx], xmm0
    mov rsp, rbp
    pop rdi
    pop rsi
    pop rbx
    pop rbp
    ret
