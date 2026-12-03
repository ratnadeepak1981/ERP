import {
  Component,
  Input,
  Output,
  EventEmitter,
  ChangeDetectionStrategy,
  signal,
  effect
} from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { InputTextModule } from 'primeng/inputtext';

@Component({
  selector: 'app-table-search',
  standalone: true,
  imports: [CommonModule, FormsModule, InputTextModule],
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    <div class="table-search-box">
      <i class="pi pi-search search-icon" aria-hidden="true"></i>
      <input
        pInputText
        type="text"
        [ngModel]="currentValue()"
        (ngModelChange)="onModelChange($event)"
        (keydown.escape)="clear()"
        [placeholder]="placeholder"
        [attr.aria-label]="ariaLabel || placeholder"
        class="erp-table-search-input"
      />
      @if (currentValue()) {
        <button
          type="button"
          class="clear-search-btn"
          (click)="clear()"
          title="Clear search"
          aria-label="Clear search"
        >
          <i class="pi pi-times" aria-hidden="true"></i>
        </button>
      }
    </div>
  `,
  styles: [`
    .table-search-box {
      position: relative;
      display: inline-flex;
      align-items: center;
      width: 220px;
      max-width: 220px;

      .search-icon {
        position: absolute;
        left: 11px;
        color: var(--erp-text-muted, #64748b);
        font-size: 13px;
        pointer-events: none;
      }

      .erp-table-search-input {
        width: 100%;
        box-sizing: border-box;
        height: 38px;
        // Global .p-inputtext padding is !important; keep the icon gutter here too.
        padding: 0 32px 0 34px !important;
        font-size: 13.5px;
        line-height: 38px;
        border-radius: var(--erp-radius-md, 7px);
        border: 1px solid var(--erp-border-strong, #cbd5e1);
        background: var(--erp-bg-surface, #ffffff);
        color: var(--erp-text-main, #0f172a);
        transition: border-color 0.15s ease-in-out, box-shadow 0.15s ease-in-out, background-color 0.15s ease-in-out;

        &::placeholder {
          color: var(--erp-text-muted, #64748b);
          opacity: 1;
        }

        &:hover {
          border-color: var(--erp-primary, #0f6cbd);
          background: var(--erp-bg-surface, #ffffff);
        }

        &:focus {
          border-color: var(--erp-primary, #0f6cbd);
          box-shadow: 0 0 0 2px var(--erp-primary-light, #dbeafe);
          outline: none;
        }
      }

      .clear-search-btn {
        position: absolute;
        right: 8px;
        background: transparent;
        border: none;
        color: var(--erp-text-muted, #64748b);
        cursor: pointer;
        padding: 2px 4px;
        display: flex;
        align-items: center;
        justify-content: center;
        border-radius: 2px;

        &:hover {
          color: var(--erp-text-main, #0f172a);
          background-color: var(--erp-bg-secondary, #f1f5f9);
        }

        &:focus-visible {
          outline: 2px solid var(--erp-primary, #0f6cbd);
        }
      }

      @media (max-width: 640px) {
        .table-search-box {
          width: 220px;
          max-width: 100%;
        }
      }
    }
  `]
})
export class TableSearchComponent {
  @Input() placeholder: string = 'Search records...';
  @Input() ariaLabel?: string;
  @Input() debounceTimeMs: number = 250;

  @Input() set value(val: string) {
    this.currentValue.set(val || '');
  }

  @Output() searchChange = new EventEmitter<string>();
  @Output() searchClear = new EventEmitter<void>();

  readonly currentValue = signal<string>('');
  private debounceTimer: any = null;

  onModelChange(val: string): void {
    this.currentValue.set(val);
    if (this.debounceTimer) {
      clearTimeout(this.debounceTimer);
    }
    this.debounceTimer = setTimeout(() => {
      this.searchChange.emit(val);
    }, this.debounceTimeMs);
  }

  clear(): void {
    if (this.debounceTimer) {
      clearTimeout(this.debounceTimer);
    }
    this.currentValue.set('');
    this.searchChange.emit('');
    this.searchClear.emit();
  }
}
